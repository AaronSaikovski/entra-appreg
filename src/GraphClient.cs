using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

/// <summary>Shared HTTP settings: no redirects, 10-second timeout, compressed responses, HTTP/2 when available.</summary>
static class Http
{
    /// <summary>Per-request deadline, covering headers and body.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>Creates a client that never follows redirects and accepts gzip/deflate/Brotli responses.</summary>
    public static HttpClient CreateClient() =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = Timeout,
        };

    /// <summary>Creates a request that prefers HTTP/2 (multiplexed) and falls back to HTTP/1.1.</summary>
    public static HttpRequestMessage Request(HttpMethod method, Uri url, HttpContent? content = null) =>
        new(method, url)
        {
            Content = content,
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

    /// <summary>Creates a JSON request body.</summary>
    public static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");
}

/// <summary>A page of collection results.</summary>
/// <param name="Items">The items collected.</param>
/// <param name="HasMore">Whether more items exist beyond the limit.</param>
sealed record PageResult(List<JsonNode?> Items, bool HasMore);

/// <summary>An application and its settings relationships, already scrubbed of credentials.</summary>
/// <param name="Application">Application properties.</param>
/// <param name="Relationships">Owners, policies, federated credentials and similar.</param>
sealed record RegistrationSettings(JsonObject Application, JsonObject Relationships);

/// <summary>
/// Microsoft Graph v1.0 client. Requests are single-shot (no retries), redirects are not
/// followed, and failures report only the method, path and HTTP status.
/// </summary>
sealed class GraphClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly TimeSpan _timeout;

    /// <summary>Creates a client.</summary>
    /// <param name="accessToken">Graph bearer token.</param>
    /// <param name="baseUrl">Graph base URL, ending in "/v1.0/". Overridable for testing.</param>
    /// <param name="timeout">Per-request deadline (headers and body); defaults to <see cref="Http.Timeout"/>. Overridable for testing.</param>
    public GraphClient(string accessToken, string baseUrl = "https://graph.microsoft.com/v1.0/", TimeSpan? timeout = null)
    {
        _base = new Uri(baseUrl, UriKind.Absolute);
        _timeout = timeout ?? Http.Timeout;
        _http = Http.CreateClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    /// <summary>Percent-encodes a path segment.</summary>
    public static string Escape(string segment) => Uri.EscapeDataString(segment);

    /// <summary>GETs a JSON object.</summary>
    public Task<JsonObject> GetObjectAsync(string path)
    {
        Uri url = Resolve(path);
        return SendAsync(HttpMethod.Get, url, null, ParseObjectAsync);
    }

    /// <summary>GETs a typed response.</summary>
    public Task<T> GetAsync<T>(string path, JsonTypeInfo<T> responseInfo)
    {
        Uri url = Resolve(path);
        return SendAsync(HttpMethod.Get, url, null, (body, ct) => DeserializeAsync(body, responseInfo, ct));
    }

    /// <summary>GETs a JSON object, or null on 404.</summary>
    public async Task<JsonObject?> GetOptionalObjectAsync(string path)
    {
        Uri url = Resolve(path);
        return await SendAsync<JsonObject?>(HttpMethod.Get, url, null, async (body, ct) => await ParseObjectAsync(body, ct), notFoundIsNull: true);
    }

    /// <summary>POSTs a typed body and returns a typed response.</summary>
    public Task<TResponse> PostAsync<TRequest, TResponse>(
        string path, TRequest body, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo)
    {
        Uri url = Resolve(path);
        return SendAsync(HttpMethod.Post, url, Http.JsonBody(JsonSerializer.Serialize(body, requestInfo)),
            (response, ct) => DeserializeAsync(response, responseInfo, ct));
    }

    /// <summary>POSTs a typed body and returns the raw response object.</summary>
    public Task<JsonObject> PostForObjectAsync<TRequest>(string path, TRequest body, JsonTypeInfo<TRequest> requestInfo)
    {
        Uri url = Resolve(path);
        return SendAsync(HttpMethod.Post, url, Http.JsonBody(JsonSerializer.Serialize(body, requestInfo)), ParseObjectAsync);
    }

    /// <summary>PATCHes a JSON object.</summary>
    public Task PatchAsync(string path, JsonObject body) =>
        SendAsync(HttpMethod.Patch, Resolve(path), Http.JsonBody(body.ToJsonString()), IgnoreBody);

    /// <summary>Sends a DELETE.</summary>
    public Task DeleteAsync(string path) => SendAsync(HttpMethod.Delete, Resolve(path), null, IgnoreBody);

    /// <summary>Gets the single tenant organization.</summary>
    /// <returns>Tenant ID and display name.</returns>
    public async Task<(string Id, string DisplayName)> GetTenantAsync()
    {
        OrganizationList organizations = await GetAsync("organization?$select=id,displayName", AppJsonContext.Default.OrganizationList);
        if (organizations.Value is not { Count: 1 } list)
        {
            throw new AppException("Graph must return exactly one tenant organization.");
        }
        return (JsonUtil.Required(list[0].Id, "id"), list[0].DisplayName ?? "");
    }

    /// <summary>Looks up an application by object ID, then by client ID.</summary>
    /// <param name="reference">Object ID or client (application) ID.</param>
    /// <returns>The application, or null if neither lookup finds it.</returns>
    public async Task<JsonObject?> GetApplicationAsync(string reference)
    {
        JsonObject? byObjectId = await GetOptionalObjectAsync($"applications/{Escape(reference)}");
        if (byObjectId is not null)
        {
            return byObjectId;
        }
        return await GetOptionalObjectAsync($"applications(appId='{Escape(reference.Replace("'", "''"))}')");
    }

    /// <summary>Follows collection pages, validating every next link.</summary>
    /// <param name="query">First page path and query.</param>
    /// <param name="limit">Stop after this many items, or null for all.</param>
    public async Task<PageResult> GetPagesAsync(string query, int? limit = null)
    {
        Uri? next = Resolve(query);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        List<JsonNode?> items = [];
        while (next is not null)
        {
            Uri url = next;
            next = null;
            if (!seen.Add(url.AbsoluteUri))
            {
                throw new AppException("Graph returned a repeated next-page link; stopping.");
            }
            JsonObject page = await SendAsync(HttpMethod.Get, url, null, ParseObjectAsync);
            if (page["value"] is not JsonArray values)
            {
                throw new AppException("Graph application collection is missing a 'value' array.");
            }
            // Detach the items from the page (Clear unparents them) instead of deep-copying each one.
            JsonNode?[] batch = values.ToArray();
            values.Clear();

            if (limit is int max)
            {
                int remaining = Math.Max(0, max - items.Count);
                if (batch.Length > remaining)
                {
                    items.AddRange(batch.Take(remaining));
                    return new PageResult(items, HasMore: true);
                }
            }
            items.AddRange(batch);
            string? nextLink = JsonUtil.Str(page, "@odata.nextLink");
            if (limit is int cap && items.Count >= cap)
            {
                return new PageResult(items, HasMore: nextLink is not null);
            }
            next = nextLink is null ? null : ValidateNextLink(nextLink);
        }
        return new PageResult(items, HasMore: false);
    }

    /// <summary>Streams collection items without retaining or cloning all pages.</summary>
    public async IAsyncEnumerable<JsonNode?> GetItemsAsync(string query)
    {
        Uri? next = Resolve(query);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (next is not null)
        {
            Uri url = next;
            next = null;
            if (!seen.Add(url.AbsoluteUri))
            {
                throw new AppException("Graph returned a repeated next-page link; stopping.");
            }
            JsonObject page = await SendAsync(HttpMethod.Get, url, null, ParseObjectAsync);
            if (page["value"] is not JsonArray values)
            {
                throw new AppException("Graph application collection is missing a 'value' array.");
            }
            foreach (JsonNode? item in values)
            {
                yield return item;
            }
            string? nextLink = JsonUtil.Str(page, "@odata.nextLink");
            next = nextLink is null ? null : ValidateNextLink(nextLink);
        }
    }

    /// <summary>Accepts a next link only on the same origin and under the base path.</summary>
    /// <exception cref="AppException">If the link points anywhere else.</exception>
    public Uri ValidateNextLink(string raw)
    {
        if (!Uri.TryCreate(_base, raw, out Uri? url))
        {
            throw new AppException("Graph returned an invalid next-page link.");
        }
        if (url.Scheme != _base.Scheme
            || !string.Equals(url.Host, _base.Host, StringComparison.OrdinalIgnoreCase)
            || url.Port != _base.Port
            || url.UserInfo.Length > 0
            || url.Fragment.Length > 0
            || !url.AbsolutePath.StartsWith(_base.AbsolutePath, StringComparison.Ordinal))
        {
            throw new AppException("Graph returned a next-page link outside the trusted /v1.0/ endpoint.");
        }
        return url;
    }

    /// <summary>Reads an application and its settings relationships, scrubbed of credentials.</summary>
    /// <param name="reference">Object ID or client ID.</param>
    /// <returns>The settings, or null if the application does not exist.</returns>
    public async Task<RegistrationSettings?> GetRegistrationSettingsAsync(string reference)
    {
        JsonObject? application = await GetApplicationAsync(reference);
        if (application is null)
        {
            return null;
        }
        string objectId = JsonUtil.Required(application, "id");
        JsonUtil.Required(application, "appId");
        string objectPath = $"applications/{Escape(objectId)}";

        // These two properties are only returned when explicitly selected.
        JsonObject selected = await GetObjectAsync($"{objectPath}?$select=id,appId,authenticationBehaviors,managerApplications");
        foreach (string field in (string[])["authenticationBehaviors", "managerApplications"])
        {
            if (!selected.TryGetPropertyValue(field, out JsonNode? value))
            {
                throw new AppException($"Graph omitted requested application setting {field}");
            }
            selected.Remove(field);
            application[field] = value;
        }

        string[] names = ["owners", "federatedIdentityCredentials", "extensionProperties",
            "appManagementPolicies", "tokenIssuancePolicies", "tokenLifetimePolicies"];
        Task<PageResult>[] relationshipTasks = names
            .Select(name => GetPagesAsync($"{objectPath}/{name}"))
            .ToArray();
        Task<JsonObject?> creatorTask = GetOptionalObjectAsync($"{objectPath}/createdOnBehalfOf");
        PageResult[] pages = await Task.WhenAll(relationshipTasks);
        JsonObject? creator = await creatorTask;
        var relationships = new JsonObject();
        for (int i = 0; i < names.Length; i++)
        {
            relationships[names[i]] = new JsonArray(pages[i].Items.ToArray());
        }
        relationships["createdOnBehalfOf"] = creator;
        string logoUrl = JsonUtil.Str(application["info"], "logoUrl") ?? "";
        relationships["logo"] = new JsonObject { ["present"] = logoUrl.Length > 0, ["url"] = logoUrl };

        application.Remove("logo");
        Redaction.ScrubCredentials(application);
        foreach ((string name, JsonNode? value) in relationships)
        {
            if (name == "appManagementPolicies")
            {
                Redaction.ScrubAppManagementPolicies(value);
            }
            else
            {
                Redaction.ScrubCredentials(value);
            }
        }
        return new RegistrationSettings(application, relationships);
    }

    private Uri Resolve(string path) => new(_base, path);

    /// <summary>
    /// Sends one request and parses the body straight from the response stream. Never retries;
    /// never includes response bodies in errors. The deadline covers the headers and the body.
    /// </summary>
    /// <returns>The parsed body, or default for a 404 when <paramref name="notFoundIsNull"/> is set.</returns>
    private async Task<T> SendAsync<T>(
        HttpMethod method, Uri url, HttpContent? content, Func<Stream, CancellationToken, ValueTask<T>> read, bool notFoundIsNull = false)
    {
        using var deadline = new CancellationTokenSource(_timeout);
        using HttpRequestMessage request = Http.Request(method, url, content);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw TransportError(method, url);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return default!;
                }
                throw new AppException($"Microsoft Graph {method.Method} {url.AbsolutePath} failed with HTTP {(int)response.StatusCode}.");
            }
            try
            {
                await using Stream body = await response.Content.ReadAsStreamAsync(deadline.Token);
                return await read(body, deadline.Token);
            }
            catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException or OperationCanceledException)
            {
                throw TransportError(method, url);
            }
        }
    }

    private static ValueTask<bool> IgnoreBody(Stream body, CancellationToken cancellationToken) => ValueTask.FromResult(true);

    private static async ValueTask<JsonObject> ParseObjectAsync(Stream body, CancellationToken cancellationToken) =>
        await JsonNode.ParseAsync(body, cancellationToken: cancellationToken) as JsonObject
            ?? throw new JsonException("Expected a JSON object.");

    private static async ValueTask<T> DeserializeAsync<T>(Stream body, JsonTypeInfo<T> info, CancellationToken cancellationToken) =>
        await JsonSerializer.DeserializeAsync(body, info, cancellationToken)
            ?? throw new JsonException("Expected a JSON value.");

    private static AppException TransportError(HttpMethod method, Uri url) =>
        new($"Microsoft Graph {method.Method} {url.AbsolutePath} request failed or returned invalid JSON.");
}
