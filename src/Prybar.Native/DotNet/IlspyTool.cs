using System.Text.RegularExpressions;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;

namespace Prybar.Native.DotNet;

/// <summary>An ilspycmd that answered with its version.</summary>
/// <param name="Runner">Starts it.</param>
/// <param name="Version">Letters, digits, dots and hyphens only, because it becomes part of a folder name.</param>
public sealed partial record IlspyTool(IIlspyRunner Runner, string Version)
{
    public const string TestedVersion = "9.1.0";

    /// <summary>Stops ilspycmd from asking a server for updates: an analysis must not cause network traffic.</summary>
    internal const string NoUpdateCheck = "--disable-updatecheck";

    /// <summary>What every command starts with. Empty for an old version that refuses the option.</summary>
    internal IReadOnlyList<string> Always { get; init; } = [NoUpdateCheck];

    /// <summary>Older versions were not checked for whether they keep the files of a bundle inside the output folder.</summary>
    internal bool CanUnpack => int.TryParse(Version.Split('.')[0], out var major) && major >= 9;

    public static async Task<(IlspyTool? Tool, string? Error)> StartAsync(IIlspyRunner runner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(runner);
        var run = await runner.RunAsync([NoUpdateCheck, "--version"], null, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        IReadOnlyList<string> always = [NoUpdateCheck];
        if (run.Failure is null && !VersionLine().IsMatch(run.Stdout) && (run.Stderr + run.Stdout).Contains(NoUpdateCheck, StringComparison.Ordinal))
        {
            // The option came with the check for updates, so a version that does not know it should not have the check either.
            always = [];
            run = await runner.RunAsync(["--version"], null, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        }
        if (run.Failure is not null)
            return (null, run.Failure);
        return VersionLine().Match(run.Stdout) is { Success: true } match
            ? (new IlspyTool(runner, match.Groups[1].Value) { Always = always }, null)
            : (null, $"ilspycmd did not state its version (exit code {run.ExitCode}); {FirstLine(run)}");
    }

    public string? UntestedVersionNote => Version.StartsWith(TestedVersion + ".", StringComparison.Ordinal) || Version == TestedVersion
        ? null : $"Prybar is tested with ilspycmd {TestedVersion}; version {Version} may behave differently.";

    internal static string FirstLine(IlspyRunResult run)
    {
        var text = string.IsNullOrWhiteSpace(run.Stderr) ? run.Stdout : run.Stderr;
        var line = text.AsSpan().Trim();
        if (line.IndexOfAny('\r', '\n') is var end and >= 0)
            line = line[..end];
        return line.Length == 0 ? "it gave no message" : line[..Math.Min(line.Length, 300)].ToString();
    }

    [GeneratedRegex(@"^(?:ilspycmd|ICSharpCode\.Decompiler): *([0-9][0-9A-Za-z.\-]{0,40})", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex VersionLine();
}

/// <summary>Probes for ilspycmd so <c>prybar doctor</c> can report it. A runner can be injected for tests.</summary>
public sealed class IlspyToolProvider(Func<IIlspyRunner?>? findRunner = null, Func<string, string?>? getEnv = null) : IToolProvider
{
    private readonly Func<IIlspyRunner?> _findRunner = findRunner ?? (() => IlspyLocator.Find() is { } path ? new IlspyRunner(path) : null);

    public string Name => "ilspycmd";

    public IReadOnlyList<string> Capabilities { get; } = ["native analyze --app and --program (C# source of .NET files, unpacking single-file .NET programs)"];

    public async Task<ToolHealth> CheckAsync(CancellationToken ct = default)
    {
        var runner = _findRunner();
        var warning = IlspyLocator.EnvironmentWarning(getEnv);
        var (tool, error) = runner is null ? (null, null) : await IlspyTool.StartAsync(runner, ct).ConfigureAwait(false);
        var message = runner is null ? $"ilspycmd not found. It is the optional command line of ILSpy, a third-party tool. {IlspyLocator.InstallHint}."
            : tool is null ? $"ilspycmd was found but does not run: {error}" : tool.UntestedVersionNote;
        return new ToolHealth
        {
            Name = Name,
            Capabilities = Capabilities,
            Available = tool is not null,
            ResolvedPath = runner?.ExecutablePath,
            Version = tool?.Version,
            Message = string.Join(' ', new[] { warning, message }.OfType<string>()) is { Length: > 0 } text ? text : null,
        };
    }
}
