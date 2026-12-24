using System.CommandLine;

namespace Prybar.Cli.Commands;

/// <summary>
/// A command that is not ended by force two seconds after Ctrl+C, because it first has to put files back that belong
/// together. It has to end by itself within seconds: every wait in it is short or listens to the cancellation.
/// </summary>
internal sealed class SelfStoppingCommand(string name, string description) : Command(name, description);
