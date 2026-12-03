using System.Text;
using System.Text.Json.Nodes;

/// <summary>Ported from graph.rs.</summary>
static class GraphTests
{
    public static void NextLinkRejectsForeignOriginUserinfoFragmentsAndPaths()
    {
        using var graph = new GraphClient("test-token", "https://graph.microsoft.com/v1.0/");
        foreach (string link in (string[])[
                     "https://attacker.example/v1.0/applications",
                     "https://user@graph.microsoft.com/v1.0/applications",
                     "https://graph.microsoft.com/v1.0/applications#fragment",
                     "https://graph.microsoft.com/beta/applications"])
        {
            Assert.Throws<AppException>(() => graph.ValidateNextLink(link));
        }
        graph.ValidateNextLink("https://graph.microsoft.com/v1.0/applications?$skiptoken=x");
    }

    public static async Task GraphDoesNotFollowRedirectsOrRetryFailedRequests()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 503, null, ("location", "https://attacker.example/"));
        using GraphClient graph = TestHelpers.Graph(server);

        AppException error = await Assert.ThrowsAsync<AppException>(() => graph.GetPagesAsync("applications?$top=1"));
        Assert.Contains("HTTP 503", error.Message);
        Assert.Equal(1, server.Requests.Count, "request count");
        Assert.Equal("/v1.0/applications", server.Requests[0].Path);
    }

    public static async Task LimitedApplicationPagesStopAfterTopAndReportMore()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200,
            $$"""{"value":[{"id":"first"}],"@odata.nextLink":"{{server.GraphBase}}applications?$skiptoken=next"}""");
        using GraphClient graph = TestHelpers.Graph(server);

        PageResult result = await graph.GetPagesAsync("applications?$top=1", limit: 1);
        Assert.Equal(1, result.Items.Count, "item count");
        Assert.Equal("first", JsonUtil.Str(result.Items[0], "id"));
        Assert.True(result.HasMore, "more pages are reported");
        Assert.Equal(1, server.Requests.Count, "request count");
    }

    public static async Task NextLinkAttackStopsBeforeASecondRequest()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200,
            """{"value":[],"@odata.nextLink":"https://attacker.example/v1.0/applications"}""");
        using GraphClient graph = TestHelpers.Graph(server);

        AppException error = await Assert.ThrowsAsync<AppException>(() => graph.GetPagesAsync("applications?$top=1"));
        Assert.Contains("outside the trusted", error.Message);
        Assert.Equal(1, server.Requests.Count, "request count");
    }

    public static async Task StreamedItemsRejectForeignNextLinks()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200,
            """{"value":[{"id":"first"}],"@odata.nextLink":"https://attacker.example/v1.0/applications"}""");
        using GraphClient graph = TestHelpers.Graph(server);

        await Assert.ThrowsAsync<AppException>(async () =>
        {
            await foreach (JsonNode? _ in graph.GetItemsAsync("applications"))
            {
            }
        });

        Assert.Equal(1, server.Requests.Count, "foreign next link is rejected before another request");
    }

    public static void RecursiveScrubbingRemovesCredentialsAndPreservesPolicyLimits()
    {
        JsonNode application = JsonNode.Parse("""
            {
              "passwordCredentials": [{"secretText": "one-time"}],
              "keyCredentials": [{"keyId": "metadata", "key": "private bytes"}],
              "optionalClaims": {"accessToken": [{"name": "auth_time"}]},
              "future": {"Authorization": "bearer value", "enabled": false}
            }
            """)!;
        Redaction.ScrubCredentials(application);
        Assert.True(application["passwordCredentials"] is null, "passwordCredentials removed");
        Assert.Equal("metadata", JsonUtil.Str(application["keyCredentials"]![0], "keyId"));
        Assert.False(application["keyCredentials"]![0]!.AsObject().ContainsKey("key"), "key material removed");
        Assert.Equal("auth_time", JsonUtil.Str(application["optionalClaims"]!["accessToken"]![0], "name"));
        Assert.False(application["future"]!.AsObject().ContainsKey("Authorization"), "Authorization removed");
        Assert.Equal(false, application["future"]!["enabled"]!.GetValue<bool>());

        JsonNode policies = JsonNode.Parse("""
            [{
              "restrictions": {
                "passwordCredentials": [{"maxLifetime": "P90D", "secretText": "injected"}],
                "other": {"privateKey": "material"}
              }
            }]
            """)!;
        Redaction.ScrubAppManagementPolicies(policies);
        JsonNode restriction = policies[0]!["restrictions"]!;
        Assert.Equal("P90D", JsonUtil.Str(restriction["passwordCredentials"]![0], "maxLifetime"));
        Assert.False(restriction["passwordCredentials"]![0]!.AsObject().ContainsKey("secretText"), "injected secret removed");
        Assert.False(restriction["other"]!.AsObject().ContainsKey("privateKey"), "private key removed");
    }
}

/// <summary>Ported from app.rs (pure functions).</summary>
static class ExportTests
{
    public static void SortingFoldChangesAsciiOnly()
    {
        Assert.Equal(0, TextUtil.AsciiFoldCompare("aZ", "AZ"));
        Assert.True(TextUtil.AsciiFoldCompare("ı", "I") > 0, "dotless i sorts after I");
    }

    public static void ExportPrunesEmptyValuesButKeepsFalseAndZero()
    {
        JsonNode raw = JsonNode.Parse(
            """{"null":null,"blank":"  ","empty":[],"emptyObject":{},"disabled":false,"count":0,"large":9007199254740993123456789}""")!;
        JsonNode cleaned = MarkdownExport.Prune(raw) ?? throw new AssertionException("remaining data is populated");
        // Unlike serde_json's sorted map, JsonObject keeps the original key order.
        Assert.Equal("""{"disabled":false,"count":0,"large":9007199254740993123456789}""", cleaned.ToJsonString());
    }

    public static void ExportRendersNestedSortedMarkdownAndEscapesText()
    {
        JsonNode value = JsonNode.Parse("""{"z":"x","a":{"items":[false,"<tag>\nnext"]}}""")!;
        var markdown = new StringBuilder();
        MarkdownExport.RenderValue(markdown, value, 0);
        Assert.Equal(
            "\n- **a**: \n  - **items**: \n    - **Item 1**: false\n    - **Item 2**: &lt;tag&gt;<br>next\n- **z**: x\n",
            markdown.ToString());
    }
}
