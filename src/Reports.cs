using System.Text;

/// <summary>Writes report files exclusively (never overwriting) and owner-only on Unix.</summary>
static class Reports
{
    private const string FallbackStem = "app-registration";
    private const int MaxSuffix = 10_000;

    /// <summary>Writes &lt;name&gt;-settings.md.</summary>
    /// <returns>The path written.</returns>
    public static string WriteSettings(string directory, string name, string contents) =>
        WriteExclusive(directory, $"{name}-settings", ".md", contents);

    /// <summary>Writes &lt;name&gt;.txt.</summary>
    /// <returns>The path written.</returns>
    public static string WriteReport(string directory, string name, string contents) =>
        WriteExclusive(directory, name, ".txt", contents);

    private static string WriteExclusive(string directory, string name, string extension, string contents)
    {
        string stem = FileStem(name);
        byte[] bytes = Encoding.UTF8.GetBytes(contents);
        for (int suffix = 0; suffix <= MaxSuffix; suffix++)
        {
            string path = Path.Combine(directory, suffix == 0 ? $"{stem}{extension}" : $"{stem}-{suffix}{extension}");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            FileStream stream;
            try
            {
                stream = new FileStream(path, options);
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
                    stream.Write(bytes);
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
