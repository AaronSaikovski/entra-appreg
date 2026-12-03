/// <summary>A runtime failure; exits with code 1.</summary>
/// <param name="message">Message shown after "Error: ".</param>
class AppException(string message) : Exception(message)
{
    /// <summary>Process exit code for this failure.</summary>
    public virtual int ExitCode => 1;
}

/// <summary>A usage failure detected after parsing (for example a duplicate name); exits with code 2.</summary>
/// <param name="message">Message shown after "Error: ".</param>
sealed class UsageException(string message) : AppException(message)
{
    /// <inheritdoc />
    public override int ExitCode => 2;
}

/// <summary>An argument-parsing failure; printed without a prefix and exits with code 2.</summary>
/// <param name="message">Message to print.</param>
sealed class CliException(string message) : Exception(message);
