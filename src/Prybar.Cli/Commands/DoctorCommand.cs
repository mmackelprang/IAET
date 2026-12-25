// CA1303: CLI output strings are intentionally not localized.
#pragma warning disable CA1303

using System.CommandLine;
using System.Text.Json;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace Prybar.Cli.Commands;

/// <summary>
/// <c>prybar doctor</c> — probes every external tool Prybar can delegate to and reports which
/// capabilities are unlocked. Read-only: it never installs anything.
/// </summary>
internal static class DoctorCommand
{
    private static readonly JsonSerializerOptions JsonOptions = Prybar.Native.NativeBinaryAnalyzer.JsonOptions;

    internal static Command Create(IServiceProvider services)
    {
        var cmd = new Command("doctor", "Check external tools (jadx, apktool, zword, ilspycmd, Ghidra, Java, Node, Playwright) and report which Prybar capabilities are available");
        var jsonOption = new Option<bool>("--json") { Description = "Emit machine-readable JSON instead of a table" };
        cmd.Add(jsonOption);

        cmd.SetAction(async (parseResult) =>
        {
            var asJson = parseResult.GetValue(jsonOption);
            var results = await RunChecksAsync(services).ConfigureAwait(false);

            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    ok = results.All(r => r.Available || r.Optional),
                    checkedAt = DateTimeOffset.UtcNow,
                    tools = results,
                }, JsonOptions));
                return;
            }

            Console.WriteLine("Prybar environment check");
            Console.WriteLine();
            foreach (var r in results)
            {
                var status = r.Available ? "OK     " : r.Optional ? "MISSING" : "ERROR  ";
                var version = string.IsNullOrEmpty(r.Version) ? string.Empty : $" {r.Version}";
                Console.WriteLine($"  [{status}] {r.Name}{version}");
                Console.WriteLine($"            unlocks: {string.Join(", ", r.Capabilities)}");
                if (!string.IsNullOrEmpty(r.ResolvedPath))
                    Console.WriteLine($"            path:    {r.ResolvedPath}");
                if (!r.Available && !string.IsNullOrEmpty(r.Message))
                    Console.WriteLine($"            fix:     {r.Message}");
                else if (!string.IsNullOrEmpty(r.Message))
                    Console.WriteLine($"            note:    {r.Message}");
            }
            Console.WriteLine();
            var missing = results.Where(r => !r.Available).Select(r => r.Name).ToList();
            Console.WriteLine(missing.Count == 0
                ? "All tools available."
                : $"Missing: {string.Join(", ", missing)}. Core web/APK workflows still run; the listed capabilities are unavailable.");
        });

        return cmd;
    }

    internal static async Task<IReadOnlyList<ToolHealth>> RunChecksAsync(IServiceProvider services, CancellationToken ct = default)
    {
        var results = new List<ToolHealth>
        {
            new()
            {
                Name = "dotnet",
                Capabilities = ["all prybar commands"],
                Available = true,
                Version = Environment.Version.ToString(),
                Optional = false,
            },
            await ProbeAsync("java", ["apk decompile (jadx)", "native analyze --decompile (Ghidra)"], "java", "-version",
                "Install a JDK (https://adoptium.net). jadx needs 11+, Ghidra 12.1 needs 21+, Ghidra 12.2 needs 25+.", ct).ConfigureAwait(false),
            await ProbeAsync("jadx", ["apk decompile", "apk analyze", "apk ble"], "jadx", "--version",
                "Install jadx from https://github.com/skylot/jadx/releases and put it on PATH, or pass --jadx-path.", ct).ConfigureAwait(false),
            await ProbeAsync("apktool", ["apk resources fallback (manifest, res/)"], "apktool", "--version",
                "Install apktool from https://apktool.org (optional fallback when jadx cannot decode resources).", ct).ConfigureAwait(false),
            await ProbeAsync("node", ["browser extension build", "crawl recipes (TypeScript)"], "node", "--version",
                "Install Node.js 20+ from https://nodejs.org.", ct).ConfigureAwait(false),
            ProbePlaywright(),
            await ProbeAsync("python3", ["prybar dashboard"], OperatingSystem.IsWindows() ? "python" : "python3", "--version",
                "Install Python 3.10+ (only needed for the legacy static dashboard script).", ct).ConfigureAwait(false),
        };

        using var scope = services.CreateScope();
        foreach (var provider in scope.ServiceProvider.GetServices<IToolProvider>())
            results.Add(await provider.CheckAsync(ct).ConfigureAwait(false));

        return results;
    }

    private static async Task<ToolHealth> ProbeAsync(string name, string[] capabilities, string executable, string versionArg, string installHint, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var run = await ToolProcess.RunAsync(executable, versionArg, timeout.Token).ConfigureAwait(false);
            // JVMs echo "Picked up JAVA_TOOL_OPTIONS: ..." before the real version line; skip such noise.
            var firstLine = run.Log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(l => !l.StartsWith("Picked up ", StringComparison.Ordinal));

            // Found but unusable, e.g. jadx on a Java that is too old.
            if (run.ExitCode != 0)
                return Missing(name, capabilities, $"Found, but `{executable} {versionArg}` failed: {firstLine ?? $"exit code {run.ExitCode}"}. {installHint}");

            return new ToolHealth
            {
                Name = name,
                Capabilities = capabilities,
                Available = true,
                Version = firstLine,
                ResolvedPath = ToolLocator.Resolve(executable),
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Missing(name, capabilities, $"Found, but `{executable} {versionArg}` did not finish within 20 seconds. {installHint}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Missing(name, capabilities, installHint);
        }
    }

    private static ToolHealth Missing(string name, string[] capabilities, string hint) => new()
    {
        Name = name,
        Capabilities = capabilities,
        Available = false,
        Message = hint,
    };

    private static ToolHealth ProbePlaywright()
    {
        string[] capabilities = ["capture start", "crawl"];
        var roots = new List<string>();
        var env = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
        if (!string.IsNullOrEmpty(env))
            roots.Add(env);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        roots.Add(Path.Combine(home, ".cache", "ms-playwright"));
        roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright"));
        roots.Add(Path.Combine(home, "Library", "Caches", "ms-playwright"));

        foreach (var root in roots.Where(Directory.Exists))
        {
            var chromium = Directory.EnumerateDirectories(root, "chromium*").FirstOrDefault();
            if (chromium is not null)
            {
                return new ToolHealth
                {
                    Name = "playwright-chromium",
                    Capabilities = capabilities,
                    Available = true,
                    ResolvedPath = chromium,
                    Version = Path.GetFileName(chromium),
                };
            }
        }

        return new ToolHealth
        {
            Name = "playwright-chromium",
            Capabilities = capabilities,
            Available = false,
            Message = "Run `pwsh bin/Release/net10.0/playwright.ps1 install chromium` (or `npx playwright install chromium`). The browser extension capture path works without it.",
        };
    }
}
