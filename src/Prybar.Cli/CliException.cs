namespace Prybar.Cli;

/// <summary>
/// The command cannot do what was asked, for a reason the user can act on. <see cref="CliRunner"/> prints the message
/// as one line and exits with 1.
/// </summary>
internal sealed class CliException : Exception
{
    public CliException() { }

    public CliException(string message) : base(message) { }

    public CliException(string message, Exception innerException) : base(message, innerException) { }
}
