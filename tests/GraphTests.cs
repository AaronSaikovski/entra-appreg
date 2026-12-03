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

    public static async Task RequestsAskForCompressedResponses()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications/object", 200, """{"id":"object"}""");
        using GraphClient graph = TestHelpers.Graph(server);

        await graph.GetObjectAsync("applications/object");

        string encodings = server.Requests[0].Headers["Accept-Encoding"];
        Assert.Contains("gzip", encodings);
        Assert.Contains("br", encodings);
    }

    public static async Task InvalidJsonIsATransportErrorWithoutTheBody()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications/object", 200, "not json: secret-body-text");
        using GraphClient graph = TestHelpers.Graph(server);

        AppException error = await Assert.ThrowsAsync<AppException>(() => graph.GetObjectAsync("applications/object"));

        Assert.Contains("invalid JSON", error.Message);
        Assert.DoesNotContain("secret-body-text", error.Message);
    }

    public static async Task PagedItemsAreDetachedAndReusable()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200, """{"value":[{"id":"first"},{"id":"second"}]}""");
        using GraphClient graph = TestHelpers.Graph(server);

        PageResult result = await graph.GetPagesAsync("applications");

        // Throws "node already has a parent" if the items were left attached to the page.
        var reused = new JsonArray(result.Items.ToArray());
        Assert.Equal("second", JsonUtil.Str(reused[1], "id"));
    }

    public static async Task DeadlineCoversASlowResponseBody()
    {
        using var server = new MockServer();
        server.OnSlowBody("GET", "/v1.0/applications/object", """{"id":"object"}""", TimeSpan.FromSeconds(5));
        using var graph = new GraphClient("test-token", server.GraphBase, timeout: TimeSpan.FromMilliseconds(300));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        AppException error = await Assert.ThrowsAsync<AppException>(() => graph.GetObjectAsync("applications/object"));

        Assert.Contains("request failed", error.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"gave up after {clock.Elapsed.TotalSeconds:0.0}s, not after the body arrived");
    }

    public static async Task TenantMustBeExactlyOneOrganization()
    {
        foreach (string body in (string[])["""{"value":[]}""", """{"value":[{"id":"a"},{"id":"b"}]}"""])
        {
            using var server = new MockServer();
            server.On("GET", "/v1.0/organization", 200, body);
            using GraphClient graph = TestHelpers.Graph(server);

            AppException error = await Assert.ThrowsAsync<AppException>(() => graph.GetTenantAsync());
            Assert.Contains("exactly one", error.Message);
        }
    }

    public static async Task RepeatedNextLinkStops()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications", 200,
            $$"""{"value":[{"id":"a"}],"@odata.nextLink":"{{server.GraphBase}}applications"}""");
        using GraphClient graph = TestHelpers.Graph(server);

        AppException error = await Assert.ThrowsAsync<AppException>(() => graph.GetPagesAsync("applications"));

        Assert.Contains("repeated", error.Message);
        Assert.Equal(1, server.Requests.Count, "request count");
    }

    public static async Task NotFoundIsNullOnlyWhereAllowed()
    {
        using var server = new MockServer();
        using GraphClient graph = TestHelpers.Graph(server);

        Assert.True(await graph.GetOptionalObjectAsync("applications/missing") is null, "optional lookup returns null on 404");
        AppException error = await Assert.ThrowsAsync<AppException>(() => graph.GetObjectAsync("applications/missing"));
        Assert.Contains("HTTP 404", error.Message);
    }

    public static async Task ApplicationLookupFallsBackToClientId()
    {
        using var server = new MockServer();
        server.On("GET", "/v1.0/applications(appId='client-id')", 200, """{"id":"object","appId":"client-id"}""");
        using GraphClient graph = TestHelpers.Graph(server);

        JsonObject? application = await graph.GetApplicationAsync("client-id");

        Assert.Equal("object", JsonUtil.Str(application, "id"));
        Assert.SequenceEqual(["/v1.0/applications/client-id", "/v1.0/applications(appId='client-id')"], server.Requests.Select(r => r.Path));
    }

    public static void ScrubbingNormalizesKeyVariantsAndEmbeddedJson()
    {
        JsonNode variants = JsonNode.Parse("""
            {"client_secret":"a","Client-Secret":"b","PRIVATEKEY":"c","keep":"d",
             "embedded":"  {\"secretText\":\"e\",\"name\":\"f\"}  ","@odata.type":"#t","@odata.etag":"g"}
            """)!;
        Redaction.ScrubCredentials(variants);
        Assert.Equal("""{"keep":"d","embedded":"{\u0022name\u0022:\u0022f\u0022}","@odata.type":"#t"}""", variants.ToJsonString());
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
        Assert.True(TextUtil.AsciiFoldCompare("ab", "ABC") < 0, "a prefix sorts first");
        Assert.True(TextUtil.AsciiFoldCompare("é", "z") > 0, "non-ASCII sorts after ASCII, like UTF-8 bytes");
        Assert.True(TextUtil.AsciiFoldCompare("\U0001F600", "\uFFFD") > 0, "supplementary characters sort by code point");
        Assert.Equal(0, TextUtil.AsciiFoldCompare(null, ""));
    }

    public static void ExportSkipsEmptyValuesButKeepsFalseAndZero()
    {
        JsonNode raw = JsonNode.Parse(
            """{"null":null,"blank":"  ","empty":[],"emptyObject":{"inner":[null," "]},"items":[null,"",3],"disabled":false,"count":0,"large":9007199254740993123456789}""")!;
        var markdown = new StringBuilder();
        MarkdownExport.RenderValue(markdown, raw, 0);
        Assert.Equal(
            "\n- **count**: 0\n- **disabled**: false\n- **items**: \n  - **Item 1**: 3\n- **large**: 9007199254740993123456789\n",
            markdown.ToString());
        Assert.True(MarkdownExport.IsEmpty(JsonNode.Parse("""{"a":[{"b":null}],"c":"  "}""")), "nested empties are empty");
        Assert.False(MarkdownExport.IsEmpty(JsonValue.Create(false)), "false is a value");
    }

    public static void ExportRendersNestedSortedMarkdownAndEscapesText()
    {
        JsonNode value = JsonNode.Parse("""{"z":"x","a":{"items":[false,"<tag>\nnext"]}}""")!;
        var markdown = new StringBuilder();
        MarkdownExport.RenderValue(markdown, value, 0);
        Assert.Equal(
            "\n- **a**: \n  - **items**: \n    - **Item 1**: false\n    - **Item 2**: &lt;tag&gt;<br>next\n- **z**: x\n",
            markdown.ToString());

        markdown.Clear();
        MarkdownExport.RenderValue(markdown, JsonValue.Create("[link](x) *b* _i_ `c` #h |t| ~s~ \\ & \"q\" 'a'")!, 0);
        Assert.Equal(
            "&#91;link&#93;(x) &#42;b&#42; &#95;i&#95; &#96;c&#96; &#35;h &#124;t&#124; &#126;s&#126; &#92; &amp; &#34;q&#34; &#39;a&#39;\n",
            markdown.ToString());
        Assert.Equal("plain\n", Render("plain"));

        static string Render(string text)
        {
            var output = new StringBuilder();
            MarkdownExport.RenderValue(output, JsonValue.Create(text)!, 0);
            return output.ToString();
        }
    }
}
