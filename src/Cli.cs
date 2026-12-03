using System.Globalization;
using System.Text.Json;

/// <summary>Commands, which double as help topics.</summary>
enum Command { General, Create, ExposeApi, List, Delete, Export }

/// <summary>What the parsed command line asks for.</summary>
enum InvocationKind { NoArguments, Help, Version, Run }

/// <summary>Result of parsing the command line.</summary>
/// <param name="Kind">What to do.</param>
/// <param name="Topic">Help topic, for <see cref="InvocationKind.Help"/>.</param>
/// <param name="RunOptions">Validated options, for <see cref="InvocationKind.Run"/>.</param>
sealed record Invocation(InvocationKind Kind, Command Topic = Command.General, Options? RunOptions = null);

/// <summary>Validated options for one command.</summary>
sealed class Options
{
    /// <summary>The command to run.</summary>
    public required Command Command { get; init; }

    /// <summary>Text options by name (without the leading dashes).</summary>
    public SortedDictionary<string, string> Text { get; } = new(StringComparer.Ordinal);

    /// <summary>Redirect URIs, split on commas and trimmed.</summary>
    public List<string> Redirects { get; set; } = [];

    /// <summary>Whether any redirect URI option was given (even an empty one).</summary>
    public bool RedirectsSupplied { get; set; }

    /// <summary>--json was given.</summary>
    public bool Json { get; set; }

    /// <summary>--create-secret was given.</summary>
    public bool CreateSecret { get; set; }

    /// <summary>--all was given.</summary>
    public bool All { get; set; }

    /// <summary>Maximum applications to list (from --top; default 50).</summary>
    public int ListLimit { get; set; } = 50;

    /// <summary>Gets a text option, or null if it was not given.</summary>
    /// <param name="key">Option name without dashes.</param>
    public string? this[string key] => Text.TryGetValue(key, out string? value) ? value : null;

    /// <summary>Whether a text option was given.</summary>
    /// <param name="key">Option name without dashes.</param>
    public bool Has(string key) => Text.ContainsKey(key);
}

/// <summary>Strict command-line parsing, matching the Rust version's rules and messages.</summary>
static class Cli
{
    private const int MaxParamsFile = 1 << 20;

    private static readonly HashSet<string> TextOptions = new(StringComparer.Ordinal)
    {
        "appid", "name", "audience", "scope-name", "scope-display-name", "scope-description",
        "scope-consent", "scope-user-display-name", "scope-user-description", "scope-state", "top",
        "secret-expiry", "secret-start", "secret-end", "keyvault-uri", "keyvault-secret-name", "params-file",
    };

    private static readonly string[] AllOptionNames =
    [
        "appid", "name", "redirect-urls", "audience", "scope-name", "scope-display-name",
        "scope-description", "scope-consent", "scope-user-display-name", "scope-user-description",
        "scope-state", "create-secret", "secret-expiry", "secret-start", "secret-end", "keyvault-uri",
        "keyvault-secret-name", "top", "json", "all",
    ];

    private static readonly string[] ScopeOptionNames =
    [
        "scope-name", "scope-display-name", "scope-description", "scope-consent",
        "scope-user-display-name", "scope-user-description", "scope-state",
    ];

    /// <summary>Parses and validates the command line.</summary>
    /// <param name="args">Raw arguments.</param>
    /// <returns>What to do.</returns>
    /// <exception cref="CliException">If the arguments are invalid.</exception>
    public static Invocation Parse(IReadOnlyList<string> args)
    {
        bool commandGiven = args.Count > 0 && !args[0].StartsWith('-');
        string command = commandGiven ? args[0] : "create";
        List<string> words = commandGiven ? args.Skip(1).ToList() : args.ToList();
        string canonical = TextUtil.AsciiLower(command);

        if (commandGiven && canonical == "help")
        {
            string name = words.Count > 0 ? TextUtil.AsciiLower(words[0]) : "general";
            if (name == "general")
            {
                return new Invocation(InvocationKind.Help, Command.General);
            }
            return CommandTopic(name) is { } helpTopic
                ? new Invocation(InvocationKind.Help, helpTopic)
                : throw new CliException(
                    $"No help for '{name}'. Try: help, help create, help expose-api, help list, help delete, help export.");
        }

        Command topic = CommandTopic(canonical) ?? throw new CliException(
            $"Unknown command: {canonical}. Use 'create', 'expose-api', 'list', 'delete', 'export' or 'help' (see --help).");
        if (words.Contains("--version"))
        {
            return new Invocation(InvocationKind.Version);
        }
        if (words.Contains("--help") || words.Contains("-h"))
        {
            return new Invocation(InvocationKind.Help, commandGiven ? topic : Command.General);
        }
        if (words.Count == 0 && !commandGiven)
        {
            return new Invocation(InvocationKind.NoArguments);
        }

        var options = new Options { Command = topic };
        for (int index = 0; index < words.Count; index++)
        {
            string arg = words[index];
            if (arg == "--" || !arg.StartsWith("--", StringComparison.Ordinal) || arg.Contains('='))
            {
                throw UnknownArgument(arg);
            }
            string name = arg[2..];
            switch (name)
            {
                case "json":
                    options.Json = true;
                    continue;
                case "create-secret":
                    options.CreateSecret = true;
                    continue;
                case "all":
                    options.All = true;
                    continue;
            }
            bool isRedirect = name is "redirect-urls" or "redirect-url";
            if (!isRedirect && !TextOptions.Contains(name))
            {
                throw UnknownArgument(arg);
            }
            if (index + 1 >= words.Count)
            {
                throw UnknownArgument(arg);
            }
            string value = words[++index];
            if (value.StartsWith("--", StringComparison.Ordinal))
            {
                throw new CliException("Expected a value, not a following long option. Run with --help for usage.");
            }
            if (isRedirect)
            {
                options.Redirects.Add(value);
                options.RedirectsSupplied = true;
            }
            else
            {
                options.Text[name] = value;
            }
        }

        if (options["params-file"] is { } paramsPath)
        {
            ApplyParamsFile(paramsPath, options);
        }
        Validate(options);
        return new Invocation(InvocationKind.Run, topic, options);
    }

    /// <summary>
    /// Merges options from a JSON params file. Values already given on the command line win;
    /// flags are combined with OR; null values count as absent; unknown keys are rejected.
    /// </summary>
    private static void ApplyParamsFile(string path, Options options)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new CliException("--params-file cannot be blank.");
        }

        byte[] bytes;
        try
        {
            using FileStream stream = File.OpenRead(path);
            bytes = ReadAtMost(stream, MaxParamsFile + 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new CliException($"Could not read --params-file: {ex.Message}");
        }
        if (bytes.Length > MaxParamsFile)
        {
            throw new CliException($"--params-file {path} is larger than {MaxParamsFile} bytes.");
        }

        ReadOnlyMemory<byte> json = bytes;
        if (json.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            json = json[3..];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new CliException($"--params-file {path} is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new CliException($"--params-file {path} must contain a JSON object.");
            }

            // Sorted so the first unknown key reported is deterministic (as in the Rust version).
            var entries = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                entries[property.Name] = property.Value;
            }

            foreach ((string key, JsonElement value) in entries)
            {
                if (value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }
                CliException TypeError(string expected) =>
                    new($"--params-file {path}: {TextUtil.DebugQuote(key)} must be {expected}.");

                if (key == "redirect-urls")
                {
                    List<string> list = [];
                    if (value.ValueKind == JsonValueKind.String)
                    {
                        list.Add(value.GetString()!);
                    }
                    else if (value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in value.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.String)
                            {
                                throw TypeError("a string or an array of strings");
                            }
                            list.Add(item.GetString()!);
                        }
                    }
                    else
                    {
                        throw TypeError("a string or an array of strings");
                    }
                    if (!options.RedirectsSupplied)
                    {
                        options.Redirects = list;
                        options.RedirectsSupplied = true;
                    }
                }
                else if (key is "create-secret" or "json" or "all")
                {
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw TypeError("true or false");
                    }
                    bool flag = value.GetBoolean();
                    switch (key)
                    {
                        case "create-secret": options.CreateSecret |= flag; break;
                        case "json": options.Json |= flag; break;
                        default: options.All |= flag; break;
                    }
                }
                else if (TextOptions.Contains(key) && key != "params-file")
                {
                    bool numberOption = key is "top" or "secret-expiry";
                    string text;
                    if (value.ValueKind == JsonValueKind.String)
                    {
                        text = value.GetString()!;
                    }
                    else if (numberOption && value.ValueKind == JsonValueKind.Number)
                    {
                        if (!value.TryGetInt64(out long number))
                        {
                            throw TypeError("a string or a whole number");
                        }
                        text = number.ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        throw TypeError(numberOption ? "a string or a whole number" : "a string");
                    }
                    options.Text.TryAdd(key, text);
                }
                else
                {
                    throw new CliException($"--params-file {path} contains unknown key {TextUtil.DebugQuote(key)}.");
                }
            }
        }
    }

    private static byte[] ReadAtMost(Stream stream, int limit)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while (buffer.Length < limit && (read = stream.Read(chunk, 0, (int)Math.Min(chunk.Length, limit - buffer.Length))) > 0)
        {
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Applies per-command rules: required options, allowed options and value formats.</summary>
    private static void Validate(Options options)
    {
        if (options.RedirectsSupplied)
        {
            options.Redirects = options.Redirects
                .SelectMany(value => value.Split(','))
                .Select(part => part.Trim())
                .Where(part => part.Length > 0)
                .ToList();
        }
        if (options["appid"] is { } appId && string.IsNullOrWhiteSpace(appId))
        {
            throw new CliException("--appid cannot be blank; omit it when creating a new application.");
        }
        bool hasId = options["appid"] is { } id && id != "no-id";

        switch (options.Command)
        {
            case Command.Export:
                if (options.All && options.Has("appid"))
                {
                    throw new CliException("export accepts either --appid or --all, not both.");
                }
                if (!options.All && !hasId)
                {
                    throw new CliException("export requires --appid <application object id or client id> or --all.");
                }
                RejectOutside(options, "appid", "all");
                break;

            case Command.Delete:
                if (!hasId)
                {
                    throw new CliException("delete requires --appid <application object id or client id>.");
                }
                RejectOutside(options, "appid");
                break;

            case Command.ExposeApi:
                if (!hasId)
                {
                    throw new CliException("expose-api requires --appid <application object id or client id>.");
                }
                if (string.IsNullOrWhiteSpace(options["scope-name"]))
                {
                    throw new CliException("expose-api requires --scope-name.");
                }
                RejectOutside(options, ["appid", .. ScopeOptionNames]);
                break;

            case Command.List:
                RejectOutside(options, "name", "top", "json");
                if (options["name"] is { } listName && string.IsNullOrWhiteSpace(listName))
                {
                    throw new CliException("--name cannot be blank.");
                }
                if (options["top"] is { } top)
                {
                    string trimmed = top.Trim();
                    if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        options.ListLimit = int.MaxValue;
                    }
                    else if (int.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int limit) && limit > 0)
                    {
                        options.ListLimit = limit;
                    }
                    else
                    {
                        throw new CliException($"--top must be a positive whole number or 'all', got: {top}");
                    }
                }
                break;

            case Command.Create:
                if (options.All)
                {
                    throw new CliException("--all can only be used with the export command.");
                }
                RejectOutside(options,
                [
                    "appid", "name", "redirect-urls", "audience", .. ScopeOptionNames, "create-secret",
                    "secret-expiry", "secret-start", "secret-end", "keyvault-uri", "keyvault-secret-name",
                ]);
                break;
        }
    }

    private static void RejectOutside(Options options, params string[] allowed)
    {
        List<string> rejected = [];
        foreach (string name in AllOptionNames)
        {
            bool set = name switch
            {
                "redirect-urls" => options.RedirectsSupplied,
                "create-secret" => options.CreateSecret,
                "json" => options.Json,
                "all" => options.All,
                _ => options.Has(name),
            };
            if (set && !allowed.Contains(name))
            {
                rejected.Add($"--{name}");
            }
        }
        if (rejected.Count > 0)
        {
            throw new CliException($"{string.Join(", ", rejected)} can't be used with the {CommandName(options.Command)} command.");
        }
    }

    private static string CommandName(Command command) => command switch
    {
        Command.ExposeApi => "expose-api",
        Command.List => "list",
        Command.Delete => "delete",
        Command.Export => "export",
        _ => "create",
    };

    private static Command? CommandTopic(string name) => name switch
    {
        "create" => Command.Create,
        "expose-api" => Command.ExposeApi,
        "list" => Command.List,
        "delete" => Command.Delete,
        "export" => Command.Export,
        _ => null,
    };

    private static CliException UnknownArgument(string value) =>
        new($"Unknown or incomplete argument: {value}. Run with --help for usage.");

    /// <summary>Returns help text for a topic.</summary>
    /// <param name="topic">Help topic.</param>
    /// <param name="version">Version string for the general help header.</param>
    public static string HelpText(Command topic, string version) => topic switch
    {
        Command.Create => """
            create - create an app registration for a single-page app (the default command)

            USAGE
              entra-appreg [create] --name <display name> [options]

            OPTIONS
              --name <text>                   Display name (must be unique in the tenant).
              --appid <object or client id>   If this app already exists, do nothing.
              --redirect-urls <uri[,uri...]>  SPA redirect URIs. Repeatable; --redirect-url also works.
              --audience <type>               AzureADMyOrg (default), AzureADMultipleOrgs,
                                              AzureADandPersonalMicrosoftAccount, PersonalMicrosoftAccount.
              --scope-name <name>             Also expose an API scope (see 'help expose-api' for --scope-*).
              --create-secret                 Add a client secret.
              --secret-expiry <days|custom>   90, 180 (default), 365, 545, 730 or custom.
              --secret-start <DD/MM/YYYY>     Custom lifetime start (today or later).
              --secret-end <DD/MM/YYYY>       Custom lifetime end (required for custom).
              --keyvault-uri <uri>            Store the secret in this vault (https://<name>.vault.azure.net).
              --keyvault-secret-name <name>   Key Vault secret name (letters, digits and hyphens).
              --params-file <file.json>       Read options from a JSON object; CLI values override.

            Writes a details report (<name>.txt, owner-only on Unix) to the current directory.
            Without Key Vault options, the report holds the plaintext secret.

            """,
        Command.ExposeApi => """
            expose-api - add an API scope to an existing app registration

            USAGE
              entra-appreg expose-api --appid <object or client id> --scope-name <name> [options]

            OPTIONS
              --scope-name <name>               1-120 letters, digits, '.', '_' or '-'; not starting with '.'.
              --scope-display-name <text>       Admin consent display name.
              --scope-description <text>        Admin consent description.
              --scope-consent <admins|users>    Who can consent (default admins).
              --scope-user-display-name <text>  User consent display name (needs --scope-consent users).
              --scope-user-description <text>   User consent description (needs --scope-consent users).
              --scope-state <enabled|disabled>  Default enabled.

            Also sets v2 access tokens and adds the auth_time optional claim.

            """,
        Command.List => """
            list - list the app registrations in the tenant (read-only)

            USAGE
              entra-appreg list [--name <prefix>] [--top <n|all>] [--json]

            OPTIONS
              --name <prefix>   Only names starting with this text.
              --top <n|all>     Maximum to show (default 50).
              --json            Write a JSON array to stdout; tenant details go to stderr.

            """,
        Command.Delete => """
            delete - delete an app registration after typed confirmation

            USAGE
              entra-appreg delete --appid <object or client id>

            Requires an interactive terminal. Type 'yes' at the prompt to delete.

            """,
        Command.Export => """
            export - document app registration settings as Markdown (read-only)

            USAGE
              entra-appreg export --appid <object or client id>
              entra-appreg export --all

            Writes <name>-settings.md (owner-only on Unix) to the current directory. Secrets,
            key material and tokens are removed.

            """,
        _ => $"""
            entra-appreg {version} - manage Microsoft Entra ID app registrations for single-page apps

            USAGE
              entra-appreg [command] [options]

            COMMANDS
              create           (default) Create an app registration. The word can be omitted.
              expose-api       Add an API scope to an app that already exists.
              list             List the app registrations in the tenant (read-only).
              delete           Delete an existing app registration after confirmation.
              export           Document one or all app registrations in Markdown (read-only).
              help [command]   Show command help.

            OPTIONS
              --params-file <file.json>  Read options from one JSON object; CLI values override.
              -h, --help                 Show help.
              --version                  Show version.

            AUTHENTICATION
              Requires Azure CLI (az) and an existing sign-in: az login. Help/version need no login.

            """,
    };
}
