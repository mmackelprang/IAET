using Prybar.Core.Abstractions;
using Prybar.Core.Models;

namespace Prybar.Native.Zword;

/// <summary>Probes for zword so <c>prybar doctor</c> can report it. A runner can be injected for tests.</summary>
public sealed class ZwordToolProvider(Func<IZwordRunner?>? findRunner = null, Func<string, string?>? getEnv = null) : IToolProvider
{
    private readonly Func<IZwordRunner?> _findRunner = findRunner ?? (() => ZwordLocator.Find() is { } path ? new ZwordRunner(path) : null);

    public string Name => "zword";

    public IReadOnlyList<string> Capabilities { get; } =
        ["native analyze (PE/Mach-O imports and exports, functions, --decompile)", "native function (callers, callees, pseudocode)"];

    public async Task<ToolHealth> CheckAsync(CancellationToken ct = default)
    {
        var runner = _findRunner();
        var warning = ZwordLocator.EnvironmentWarning(getEnv);
        if (runner is null)
        {
            return new ToolHealth
            {
                Name = Name,
                Capabilities = Capabilities,
                Available = false,
                Message = $"{(warning is null ? string.Empty : warning + " ")}zword not found. It is an optional third-party tool: get {ZwordClient.TestedVersion} from https://github.com/sai2fast/zword/releases and put it on PATH, or set {ZwordLocator.EnvironmentVariable}.",
            };
        }

        var (version, error) = await new ZwordClient(runner, string.Empty, TimeSpan.FromSeconds(20)).GetVersionAsync(ct).ConfigureAwait(false);
        return new ToolHealth
        {
            Name = Name,
            Capabilities = Capabilities,
            Available = version is not null,
            ResolvedPath = runner.ExecutablePath,
            Version = version,
            Message = JoinNotes(warning, version is null ? $"zword was found but does not run: {error}" : ZwordClient.UntestedVersionNote(version)),
        };
    }

    private static string? JoinNotes(params string?[] notes) => string.Join(' ', notes.OfType<string>()) is { Length: > 0 } text ? text : null;
}
