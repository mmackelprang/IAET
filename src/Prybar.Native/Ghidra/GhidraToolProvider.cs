using Prybar.Core.Abstractions;
using Prybar.Core.Models;

namespace Prybar.Native.Ghidra;

/// <summary>Probes for a Ghidra installation so <c>prybar doctor</c> and <c>prybar native analyze</c> can report it.</summary>
public sealed class GhidraToolProvider : IToolProvider
{
    public string Name => "ghidra";

    public IReadOnlyList<string> Capabilities { get; } = ["native analyze --decompile", "native function", "native search (function names)"];

    public async Task<ToolHealth> CheckAsync(CancellationToken ct = default)
    {
        var launcher = GhidraLocator.FindAnalyzeHeadless();
        if (launcher is null)
        {
            return new ToolHealth
            {
                Name = Name,
                Capabilities = Capabilities,
                Available = false,
                Message = "Ghidra not found. Install from https://github.com/NationalSecurityAgency/ghidra/releases and set GHIDRA_INSTALL_DIR (or PRYBAR_GHIDRA_PATH) to the install directory. Ghidra 12.2 needs JDK 25, 12.1 needs JDK 21.",
            };
        }

        string? version = null, java = null;
        var root = Path.GetDirectoryName(Path.GetDirectoryName(launcher));
        if (root is not null)
        {
            var props = Path.Combine(root, "Ghidra", "application.properties");
            if (File.Exists(props))
            {
                foreach (var line in await File.ReadAllLinesAsync(props, ct).ConfigureAwait(false))
                {
                    if (line.StartsWith("application.version=", StringComparison.Ordinal))
                        version = line["application.version=".Length..].Trim();
                    else if (line.StartsWith("application.java.min=", StringComparison.Ordinal))
                        java = line["application.java.min=".Length..].Trim();
                }
            }
        }

        return new ToolHealth
        {
            Name = Name,
            Capabilities = Capabilities,
            Available = true,
            ResolvedPath = launcher,
            Version = version,
            Message = $"Headless analyzer available{(string.IsNullOrEmpty(java) ? string.Empty : $"; it needs JDK {java} or later, which is not checked here")}. Static ELF/strings analysis works without it; decompilation and call graphs need it.",
        };
    }
}
