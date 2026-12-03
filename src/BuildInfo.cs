using System.Reflection;

/// <summary>Version information embedded at build time.</summary>
static class BuildInfo
{
    /// <summary>
    /// Returns "version (commit hash)". The version comes from ENTRA_APPREG_VERSION at build
    /// time (default 0.1.0); the SDK appends the git commit when built inside a repository.
    /// </summary>
    public static string FullVersion()
    {
        string informational = typeof(BuildInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        int plus = informational.IndexOf('+');
        string version = plus < 0 ? informational : informational[..plus];
        string commit = plus < 0 ? "none" : informational[(plus + 1)..];
        if (commit.Length > 12)
        {
            commit = commit[..12];
        }
        return $"{version} (commit {commit})";
    }
}
