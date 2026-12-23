using System.Text;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.JsAnalysis;

namespace Prybar.Native.Electron;

/// <summary>Finds addresses and server calls in the scripts of an Electron archive. The archive is not unpacked to disk.</summary>
public static class ElectronAnalyzer
{
    public const string ArchiveProvider = "asar-reader";
    public const string ScriptProvider = "js-analysis";

    internal const long MaxScript = 32 * 1024 * 1024;
    internal const long MaxScripts = 256 * 1024 * 1024;

    private static readonly string[] ScriptExtensions = [".js", ".cjs", ".mjs", ".html", ".htm"];

    internal static bool IsScript(string path) => ScriptExtensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>True for a third-party package. Its addresses are mostly links to documentation.</summary>
    internal static bool IsPackage(string path) =>
        path.StartsWith("node_modules/", StringComparison.Ordinal) || path.Contains("/node_modules/", StringComparison.Ordinal);

    /// <param name="path">The archive, or the copy that <see cref="ElectronFolder"/> made.</param>
    /// <param name="projectRelativePath">Its path in the project.</param>
    /// <param name="kind">Archive or folder.</param>
    /// <param name="ct">Cancels the analysis.</param>
    public static async Task<NativeBinaryInfo> AnalyzeAsync(string path, string projectRelativePath, AppFileKind kind, CancellationToken ct = default)
    {
        var sha = await NativeAnalysisCache.HashFileAsync(path, ct).ConfigureAwait(false);
        var fileName = Path.GetFileName(path);
        var archive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var _ = archive.ConfigureAwait(false);

        var limitations = new List<string>();
        var evidence = new List<Evidence>();
        var addresses = new FoundAddresses();
        Evidence NewEvidence(EvidenceKind evidenceKind, string provider, string location, ConfidenceLevel confidence, IReadOnlyList<string> limits) => new()
        {
            Kind = evidenceKind,
            Provider = provider,
            Artifact = projectRelativePath,
            ArtifactSha256 = sha,
            Location = location,
            Confidence = confidence,
            Limitations = limits,
        };

        var info = new NativeBinaryInfo
        {
            Path = projectRelativePath,
            Sha256 = sha,
            Kind = kind,
            SizeBytes = archive.Length,
            Format = BinaryFormat.Unknown,
            Architecture = "JavaScript",
        };

        AsarContent content;
        try
        {
            content = AsarReader.Read(archive);
        }
        catch (InvalidDataException ex)
        {
            var problem = $"The archive could not be read, so its JavaScript was not analyzed: {ex.Message}";
            return info with
            {
                Providers = [ArchiveProvider],
                Limitations = [problem],
                Evidence = [NewEvidence(EvidenceKind.Unknown, ArchiveProvider, "file table", ConfidenceLevel.Low, [problem])],
                Unknowns = [Question($"What does the JavaScript in {fileName} do? {problem}", "Get an undamaged copy, or look for a program that changed the archive format.")],
            };
        }

        PackageManifest? package = null;
        if (content.Entries.FirstOrDefault(x => x.Path == "package.json") is { } manifest)
        {
            if (manifest.Size <= PackageReader.MaxFile)
            {
                var bytes = new byte[manifest.Size];
                archive.Position = manifest.Offset;
                await archive.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                package = PackageReader.Read(bytes);
            }
            if (package is null)
                limitations.Add("Its package.json is damaged or too large, so the name, version and packages of the application are not known.");
            else
                evidence.Add(NewEvidence(EvidenceKind.Observation, ArchiveProvider, $"package.json: name, version and {package.DependencyTotal} packages", ConfidenceLevel.High, ["The author wrote this file, and nothing checks it", "Packages that the scripts already contain can be missing"]));
        }

        var scripts = content.Entries.Where(e => IsScript(e.Path)).ToList();
        var packages = scripts.RemoveAll(e => IsPackage(e.Path));
        // Code that V8 compiled ahead of time has the extension .jsc.
        var compiled = content.Entries.Count(e => e.Path.EndsWith(".jsc", StringComparison.OrdinalIgnoreCase));
        int read = 0, tooLarge = 0;
        long total = 0, lastOffset = -1;
        foreach (var script in scripts)
        {
            ct.ThrowIfCancellationRequested();
            if (script.Size > MaxScript || total + script.Size > MaxScripts)
            {
                tooLarge++;
                continue;
            }
            read++;
            if (script.Size == 0 || script.Offset == lastOffset)
                continue;
            lastOffset = script.Offset;
            total += script.Size;
            var bytes = new byte[script.Size];
            archive.Position = script.Offset;
            await archive.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            var text = Encoding.UTF8.GetString(bytes);
            var calls = FetchCallExtractor.Extract(text, script.Path);
            if (calls.Count == FetchCallExtractor.MaxCalls)
                limitations.Add($"{ShortText.Of(script.Path, 200)}: the search for calls ended after {FetchCallExtractor.MaxCalls}.");
            addresses.Add(calls);
            addresses.Add(WebSocketUrlExtractor.Extract(text, script.Path));
            addresses.Add(UrlExtractor.Extract(text, script.Path));
        }

        foreach (var (reason, count) in content.Skipped)
            limitations.Add($"{count} {(count == 1 ? "entry" : "entries")} of the archive {(count == 1 ? "was" : "were")} skipped: {reason}.");
        if (tooLarge > 0)
            limitations.Add($"{tooLarge} scripts were not read, because they are over the size limit.");
        if (compiled > 0)
            limitations.Add($"{compiled} files hold compiled JavaScript (.jsc), which cannot be read.");
        // Everything above is a gap to look into; packages are left out on purpose.
        var gaps = limitations.ToList();
        if (packages > 0)
            limitations.Add($"{packages} scripts of third-party packages (node_modules) were not read.");
        if (addresses.Total > FoundAddresses.MaxStored)
            limitations.Add($"Only {FoundAddresses.MaxStored} of {addresses.Total}{(addresses.IsFull ? " or more" : string.Empty)} addresses are stored.");
        limitations.Add("Only addresses written out in the scripts were found, not those that are put together from parts.");

        evidence.Add(NewEvidence(EvidenceKind.Observation, ArchiveProvider, $"file table: {content.TotalFiles} files, {read} scripts read", gaps.Count == 0 ? ConfidenceLevel.High : ConfidenceLevel.Medium, gaps));
        if (addresses.Total > 0)
            evidence.Add(NewEvidence(EvidenceKind.Observation, ScriptProvider, "texts in the scripts", ConfidenceLevel.Medium, ["An address in a script does not show that the program contacts it"]));
        if (addresses.Calls > 0)
            evidence.Add(NewEvidence(EvidenceKind.Inference, ScriptProvider, $"{addresses.Calls} fetch and XMLHttpRequest calls", ConfidenceLevel.Medium, ["The HTTP method is read from the text near the call", "Static only: not observed at run time"]));

        return info with
        {
            Urls = addresses.Best(),
            Package = package,
            Providers = [ArchiveProvider, ScriptProvider],
            Limitations = limitations,
            Evidence = evidence,
            Unknowns = gaps.Count == 0 ? [] : [Question($"What is in the parts of {fileName} that were not read? {string.Join(' ', gaps)}", "Look at these files in the installed application, and say in the report that they were not read.")],
        };

        ResidualUnknown Question(string question, string action) => new()
        {
            Id = $"electron-{fileName}",
            Question = question,
            Source = ArchiveProvider,
            Context = projectRelativePath,
            SuggestedAction = action,
        };
    }
}
