using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

/// <summary>Writes reports exclusively with owner-only permissions on every supported OS.</summary>
static class Reports
{
    private const string FallbackStem = "app-registration";
    private const int MaxSuffix = 10_000;

    /// <summary>Writes &lt;name&gt;-settings.md.</summary>
    /// <returns>The path written.</returns>
    public static string WriteSettings(string directory, string name, string contents) =>
        WriteExclusive(directory, $"{name}-settings", ".md", stream => WriteUtf8(stream, writer => writer.Write(contents)));

    /// <summary>Publishes a staged Markdown stream without loading it into memory.</summary>
    public static string WriteSettingsFromStream(string directory, string name, Stream staged) =>
        WriteExclusive(directory, $"{name}-settings", ".md", target =>
        {
            staged.Seek(0, SeekOrigin.Begin);
            staged.CopyTo(target);
        });

    /// <summary>Writes &lt;name&gt;.txt.</summary>
    /// <returns>The path written.</returns>
    public static string WriteReport(string directory, string name, string contents) =>
        WriteExclusive(directory, name, ".txt", stream => WriteUtf8(stream, writer => writer.Write(contents)));

    /// <summary>The per-user directory for reports that cannot be written in the current directory.</summary>
    public static string DefaultRecoveryDirectory()
    {
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
        {
            throw new AppException("Could not locate the per-user application data directory.");
        }
        return Path.Combine(localData, "entra-appreg", "recovery");
    }

    /// <summary>Creates the directory if needed and makes it owner-only on Unix (Windows files carry their own ACL).</summary>
    /// <returns>The directory.</returns>
    public static string EnsurePrivateDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new AppException($"Could not create the private recovery directory: {ex.Message}");
        }
        return directory;
    }

    /// <summary>
    /// Creates a private read/write staging file that never outlives the process: on Unix it is
    /// unlinked as soon as it is opened; on Windows it is delete-on-close, which the OS also honors
    /// when the process is killed.
    /// </summary>
    public static FileStream CreateStagingFile(string? directory = null)
    {
        string parent = directory ?? Path.GetTempPath();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            string path = Path.Combine(parent, $"entra-appreg-{Guid.NewGuid():N}.tmp");
            try
            {
                FileStream stream = CreatePrivateFile(path, staging: true);
                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        stream.Dispose();
                        throw new AppException($"Could not secure the export staging file: {ex.Message}");
                    }
                }
                return stream;
            }
            catch (IOException) when (File.Exists(path) || Directory.Exists(path))
            {
                // Extremely unlikely GUID collision; choose another name.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new AppException($"Could not create a private export staging file: {ex.Message}");
            }
        }
        throw new AppException("Could not allocate a unique export staging file.");
    }

    private static string WriteExclusive(string directory, string name, string extension, Action<Stream> write)
    {
        string stem = FileStem(name);
        for (int suffix = 0; suffix <= MaxSuffix; suffix++)
        {
            string path = Path.Combine(directory, suffix == 0 ? $"{stem}{extension}" : $"{stem}-{suffix}{extension}");
            FileStream stream;
            try
            {
                stream = CreatePrivateFile(path, staging: false);
            }
            catch (IOException) when (File.Exists(path) || Directory.Exists(path))
            {
                continue; // Taken: try the next suffix.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new AppException($"Could not create report file: {ex.Message}");
            }

            try
            {
                using (stream)
                {
                    write(stream);
                    stream.Flush();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(path); } catch (Exception) { }
                throw new AppException($"Could not write report file: {ex.Message}");
            }
            return path;
        }
        throw new AppException("Report filename suffix exhausted.");
    }

    public static StreamWriter CreateUtf8Writer(Stream stream) =>
        new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 4096, leaveOpen: true);

    private static void WriteUtf8(Stream stream, Action<TextWriter> write)
    {
        using var writer = CreateUtf8Writer(stream);
        write(writer);
        writer.Flush();
    }

    public static void WritePlatformText(TextWriter writer, StringBuilder contents)
    {
        foreach (ReadOnlyMemory<char> chunk in contents.GetChunks())
        {
            ReadOnlySpan<char> span = chunk.Span;
            if (!OperatingSystem.IsWindows())
            {
                writer.Write(span);
                continue;
            }
            int start = 0;
            for (int i = 0; i < span.Length; i++)
            {
                if (span[i] == '\n')
                {
                    writer.Write(span[start..i]);
                    writer.Write("\r\n");
                    start = i + 1;
                }
            }
            writer.Write(span[start..]);
        }
    }

    private static FileStream CreatePrivateFile(string path, bool staging)
    {
        if (OperatingSystem.IsWindows())
        {
            return CreateWindowsPrivateFile(path, staging);
        }
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = staging ? FileAccess.ReadWrite : FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        return new FileStream(path, options);
    }

    /// <summary>
    /// Creates the file with a protected ACL naming the current user (also set as owner) and SYSTEM.
    /// The explicit user SID matters: elevated admins otherwise get BUILTIN\Administrators as owner.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsPrivateFile(string path, bool staging)
    {
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User
            ?? throw new IOException("Could not determine the current Windows user.");
        var security = new FileSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));

        FileSystemRights rights = staging
            ? FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete
            : FileSystemRights.Write;
        FileOptions fileOptions = staging ? FileOptions.DeleteOnClose : FileOptions.None;
        return new FileInfo(path).Create(FileMode.CreateNew, rights, FileShare.None, 4096, fileOptions, security);
    }

    /// <summary>
    /// Makes a safe file name: letters, digits, '-' and '_' kept, spaces become '-', everything
    /// else (including '.', '/' and '\') becomes '_'. Windows device names get a trailing '_'.
    /// </summary>
    public static string FileStem(string name)
    {
        var stem = new StringBuilder(name.Length);
        foreach (Rune rune in name.Trim().Trim('.', ' ').EnumerateRunes())
        {
            int v = rune.Value;
            if (v is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_')
            {
                stem.Append((char)v);
            }
            else if (v == ' ')
            {
                stem.Append('-');
            }
            else
            {
                stem.Append('_');
            }
        }
        if (stem.Length == 0)
        {
            stem.Append(FallbackStem);
        }
        if (IsWindowsDeviceName(stem.ToString()))
        {
            stem.Append('_');
        }
        return stem.ToString();
    }

    private static bool IsWindowsDeviceName(string stem)
    {
        string basename = stem.Split('.')[0].ToUpperInvariant();
        return basename is "CON" or "PRN" or "AUX" or "NUL"
            || (basename.Length == 4
                && (basename.StartsWith("COM", StringComparison.Ordinal) || basename.StartsWith("LPT", StringComparison.Ordinal))
                && basename[3] is >= '1' and <= '9');
    }
}
