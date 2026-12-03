using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

/// <summary>Thrown when a test assertion fails.</summary>
sealed class AssertionException(string message) : Exception(message);

/// <summary>Minimal assertions.</summary>
static class Assert
{
    public static void True(bool condition, string message = "expected true")
    {
        if (!condition)
        {
            throw new AssertionException(message);
        }
    }

    public static void False(bool condition, string message = "expected false") => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string what = "value")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new AssertionException($"{what}: expected <{expected}>, got <{actual}>");
        }
    }

    public static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual)
    {
        if (!expected.SequenceEqual(actual))
        {
            throw new AssertionException($"expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
        }
    }

    public static void Contains(string expected, string actual)
    {
        if (!actual.Contains(expected, StringComparison.Ordinal))
        {
            throw new AssertionException($"expected text containing <{expected}>, got:\n{actual}");
        }
    }

    public static void DoesNotContain(string unexpected, string actual)
    {
        if (actual.Contains(unexpected, StringComparison.Ordinal))
        {
            throw new AssertionException($"expected text without <{unexpected}>, got:\n{actual}");
        }
    }

    public static T Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertionException($"expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new AssertionException($"expected {typeof(T).Name}, but nothing was thrown");
    }

    public static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new AssertionException($"expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new AssertionException($"expected {typeof(T).Name}, but nothing was thrown");
    }
}

/// <summary>A request received by <see cref="MockServer"/>.</summary>
sealed record RecordedRequest(
    string Method, string Path, IReadOnlyDictionary<string, string> Query,
    IReadOnlyDictionary<string, string> Headers, string Body);

/// <summary>
/// A local HTTP server with canned responses, standing in for wiremock. Routes match on method
/// and path (the query string is ignored); unmatched requests get 404. Every request is recorded.
/// </summary>
sealed class MockServer : IDisposable
{
    private sealed record Route(string Method, string Path, int Status, string? Body, (string Name, string Value)[] Headers, TimeSpan BodyDelay = default);

    private readonly HttpListener _listener = new();
    private readonly List<Route> _routes = [];
    private readonly List<RecordedRequest> _requests = [];

    public MockServer()
    {
        int port;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        Uri = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(Uri);
        _listener.Start();
        _ = Task.Run(LoopAsync);
    }

    /// <summary>Server root, ending in "/".</summary>
    public string Uri { get; }

    /// <summary>A Graph base URL on this server.</summary>
    public string GraphBase => Uri + "v1.0/";

    /// <summary>Requests received so far.</summary>
    public IReadOnlyList<RecordedRequest> Requests
    {
        get { lock (_requests) { return _requests.ToList(); } }
    }

    /// <summary>Adds a canned response.</summary>
    public void On(string method, string path, int status, string? jsonBody = null, params (string Name, string Value)[] headers)
    {
        lock (_routes)
        {
            _routes.Add(new Route(method, path, status, jsonBody, headers));
        }
    }

    /// <summary>Adds a response whose headers and first byte are sent at once, and the rest of the body after a delay.</summary>
    public void OnSlowBody(string method, string path, string jsonBody, TimeSpan delay)
    {
        lock (_routes)
        {
            _routes.Add(new Route(method, path, 200, jsonBody, [], delay));
        }
    }

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
    }

    private async Task LoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            try
            {
                Handle(context);
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
            {
                // The client went away; nothing to do.
            }
        }
    }

    private void Handle(HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;
        string body;
        using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
        {
            body = reader.ReadToEnd();
        }
        string path = request.Url!.AbsolutePath;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? key in request.Headers.AllKeys)
        {
            if (key is not null)
            {
                headers[key] = request.Headers[key] ?? "";
            }
        }
        lock (_requests)
        {
            _requests.Add(new RecordedRequest(request.HttpMethod, path, ParseQuery(request.Url.Query), headers, body));
        }

        Route? route;
        lock (_routes)
        {
            route = _routes.LastOrDefault(r => r.Method == request.HttpMethod && r.Path == path);
        }

        HttpListenerResponse response = context.Response;
        if (route is null)
        {
            response.StatusCode = 404;
            response.Close();
            return;
        }
        response.StatusCode = route.Status;
        foreach ((string name, string value) in route.Headers)
        {
            if (name.Equals("location", StringComparison.OrdinalIgnoreCase))
            {
                response.RedirectLocation = value;
            }
            else
            {
                response.Headers[name] = value;
            }
        }
        if (route.Body is not null)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(route.Body);
            response.ContentType = "application/json";
            if (route.BodyDelay > TimeSpan.Zero)
            {
                response.SendChunked = true;
                response.OutputStream.Write(bytes.AsSpan(0, 1));
                response.OutputStream.Flush();
                Thread.Sleep(route.BodyDelay);
                response.OutputStream.Write(bytes.AsSpan(1));
            }
            else
            {
                response.ContentLength64 = bytes.Length;
                response.OutputStream.Write(bytes);
            }
        }
        response.Close();
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            string key = System.Uri.UnescapeDataString(equals < 0 ? pair : pair[..equals]);
            string value = equals < 0 ? "" : System.Uri.UnescapeDataString(pair[(equals + 1)..]);
            values[key] = value;
        }
        return values;
    }
}

/// <summary>A request seen by <see cref="FakeVault"/>.</summary>
sealed record VaultRequest(string Method, Uri Uri, string? Authorization, string Body);

/// <summary>
/// An in-process Key Vault for the SDK's HTTP transport. It answers unauthenticated requests with
/// Key Vault's bearer challenge (as the real service does) and authenticated ones with the
/// configured response. Every request is recorded.
/// </summary>
sealed class FakeVault(int status, string? body, params (string Name, string Value)[] headers) : HttpMessageHandler
{
    private readonly List<VaultRequest> _requests = [];

    public IReadOnlyList<VaultRequest> Requests => _requests;

    /// <summary>Requests that carried a bearer token (the challenge probe is excluded).</summary>
    public IReadOnlyList<VaultRequest> AuthorizedRequests => _requests.Where(r => r.Authorization is not null).ToList();

    public Azure.Core.Pipeline.HttpPipelineTransport Transport() => new Azure.Core.Pipeline.HttpClientTransport(this);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string content = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        string? authorization = request.Headers.Authorization?.ToString();
        _requests.Add(new VaultRequest(request.Method.Method, request.RequestUri!, authorization, content));
        if (authorization is null)
        {
            var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("") };
            challenge.Headers.TryAddWithoutValidation("WWW-Authenticate",
                "Bearer authorization=\"https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000\", resource=\"https://vault.azure.net\"");
            return challenge;
        }
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body ?? "", Encoding.UTF8, "application/json"),
        };
        foreach ((string name, string value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }
        return response;
    }
}

/// <summary>A token credential that returns a fixed token and counts calls.</summary>
sealed class FakeCredential(string token = "vault-token") : Azure.Core.TokenCredential
{
    public int Calls { get; private set; }

    public override Azure.Core.AccessToken GetToken(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        Calls++;
        return new Azure.Core.AccessToken(token, DateTimeOffset.UtcNow.AddHours(1));
    }

    public override ValueTask<Azure.Core.AccessToken> GetTokenAsync(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        new(GetToken(requestContext, cancellationToken));
}

/// <summary>Temporarily replaces an environment variable.</summary>
sealed class EnvironmentOverride : IDisposable
{
    private readonly string _name;
    private readonly string? _previous;

    public EnvironmentOverride(string name, string? value)
    {
        _name = name;
        _previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
}

/// <summary>Temporarily captures Console.Out and Console.Error.</summary>
sealed class ConsoleCapture : IDisposable
{
    private readonly TextWriter _out = Console.Out;
    private readonly TextWriter _error = Console.Error;

    public StringWriter Out { get; } = new();
    public StringWriter Error { get; } = new();

    public ConsoleCapture()
    {
        Console.SetOut(Out);
        Console.SetError(Error);
    }

    public void Dispose()
    {
        Console.SetOut(_out);
        Console.SetError(_error);
    }
}

/// <summary>A temporary directory deleted on dispose.</summary>
sealed class TempDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("entra-appreg-tests-").FullName;

    /// <summary>Writes a file in the directory and returns its path.</summary>
    public string Write(string name, string contents)
    {
        string path = System.IO.Path.Combine(Path, name);
        File.WriteAllText(path, contents);
        return path;
    }

    public int FileCount => Directory.GetFileSystemEntries(Path).Length;

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}

/// <summary>Shared helpers.</summary>
static class TestHelpers
{
    /// <summary>Parses arguments that must produce a runnable command.</summary>
    public static Options Run(params string[] args)
    {
        Invocation invocation = Cli.Parse(args);
        Assert.Equal(InvocationKind.Run, invocation.Kind, "invocation kind");
        return invocation.RunOptions!;
    }

    /// <summary>A Graph client pointed at a mock server.</summary>
    public static GraphClient Graph(MockServer server) => new("test-token", server.GraphBase);

    /// <summary>The repository root (the folder above tests/).</summary>
    public static string RepositoryRoot([CallerFilePath] string thisFile = "") =>
        System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(thisFile)!, ".."));
}
