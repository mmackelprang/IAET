using System.Security.Cryptography;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Native.Extractors;

namespace Prybar.Native.DotNet;

public sealed record DotNetOptions
{
    /// <summary>Null when it is missing or not wanted; <see cref="NoToolReason"/> says which.</summary>
    public IlspyTool? Ilspy { get; init; }
    public string NoToolReason { get; init; } = "ilspycmd was not found";

    /// <summary>For one ilspycmd process.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
    public bool UseCache { get; init; } = true;
    public required string ProjectDirectory { get; init; }

    /// <summary>Where the file was copied from: ILSpy looks up types of other assemblies there.</summary>
    public string? ReferenceDirectory { get; init; }
}

/// <summary>
/// Analyzes .NET files. Types, P/Invoke declarations and texts are read from the metadata. The C# source comes from
/// ilspycmd and stays in the project, in a folder named after the content of the file, which is also the cache.
/// </summary>
public static class DotNetAnalyzer
{
    public const string MetadataProvider = "dotnet-metadata";
    public const string IlspyProvider = "ilspycmd";
    internal const string CallProvider = "csharp-http-calls";

    /// <summary>Folder for decompiled source, relative to the project.</summary>
    public const string SourceFolder = "native/source/";

    private const int MaxBundleAssemblies = 10;
    private const long MaxSourceFile = 8 * 1024 * 1024;
    private const long MaxSource = 256 * 1024 * 1024;

    /// <summary>What .NET itself and its frameworks consist of, and translations. Such files say little about the application.</summary>
    public static bool IsFrameworkName(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase) || FrameworkNames.Any(f => name.StartsWith(f, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] FrameworkNames = ["System.", "Microsoft.", "mscorlib", "netstandard.", "WindowsBase.", "PresentationCore.", "PresentationFramework", "UIAutomation"];

    public static async Task<NativeBinaryInfo> AnalyzeAsync(string path, string projectRelativePath, DotNetOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var image = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var info = new NativeBinaryInfo
        {
            Path = projectRelativePath,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(image)),
            Kind = AppFileKind.DotNet,
            SizeBytes = image.LongLength,
            Format = BinaryFormat.Pe,
            Architecture = ".NET",
        };
        return await new Run(path, info, options).AnalyzeFileAsync(image, ct).ConfigureAwait(false);
    }

    /// <summary>Adds what the .NET files inside a single-file program show to the results of its native part.</summary>
    public static Task<NativeBinaryInfo> AddBundleAsync(string path, NativeBinaryInfo native, DotNetOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(options);
        return new Run(path, native, options).AnalyzeBundleAsync(ct);
    }

    private sealed class Run(string path, NativeBinaryInfo info, DotNetOptions options)
    {
        private readonly List<Evidence> _evidence = [];
        private readonly List<string> _limitations = [];
        private readonly List<string> _full = [];
        private readonly List<ResidualUnknown> _unknowns = [];
        private readonly List<CodeType> _types = [];
        private readonly List<NativeSymbol> _imports = [];
        private readonly FoundAddresses _addresses = new();
        private readonly string _name = Path.GetFileName(path);
        private int _typeTotal;
        private int _importTotal;
        private int _sourceFiles;
        private int _incompleteFiles;
        private int _unreadFiles;

        /// <summary>Relative to the project: one folder per file name, and in it one per content and version.</summary>
        private string FileFolder => $"{SourceFolder}{_name}/";
        private string ContentPrefix => info.Sha256[..16] + "-";

        public async Task<NativeBinaryInfo> AnalyzeFileAsync(byte[] image, CancellationToken ct)
        {
            var isSafe = AddFacts(image, null);
            var folder = FindSource();
            string? problem = null;
            if (folder is null || !options.UseCache)
                (folder, problem) = await MakeAsync(folder, isSafe ? null : UnsafeReference, DecompileFileAsync, ct).ConfigureAwait(false);
            if (folder is not null)
                await ReadSourceAsync(folder, ct).ConfigureAwait(false);
            return Finish(folder, problem, "The C# source was not made");
        }

        public async Task<NativeBinaryInfo> AnalyzeBundleAsync(CancellationToken ct)
        {
            var folder = FindSource();
            string? problem = null;
            if (folder is null || !options.UseCache)
                (folder, problem) = await MakeAsync(folder, options.Ilspy is { CanUnpack: false } old ? $"ilspycmd {old.Version} is too old to unpack it (9 or later is needed)" : null, UnpackAsync, ct).ConfigureAwait(false);
            if (folder is not null)
            {
                var root = InProject(folder);
                foreach (var assembly in Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
                {
                    var name = Path.GetFileNameWithoutExtension(assembly);
                    if (!AddFacts(await File.ReadAllBytesAsync(assembly, ct).ConfigureAwait(false), name))
                        AddLimitation($"{name}.dll: {UnsafeReference}, so its C# source was not made.");
                    else if (!Directory.Exists(Path.Combine(root, name)))
                        AddLimitation($"{name}.dll: ilspycmd could not decompile it when the program was unpacked (--no-cache tries again).");
                }
                var rest = Path.Combine(root, LeftOutFile);
                if (File.Exists(rest))
                    AddLimitation(await File.ReadAllTextAsync(rest, ct).ConfigureAwait(false));
                await ReadSourceAsync(folder, ct).ConfigureAwait(false);
            }
            return Finish(folder, problem, "The .NET code packed inside was not read");
        }

        private const string LeftOutFile = "left-out.txt";
        private const string UnsafeReference = "it refers to an assembly by a name with a path, which could lead ILSpy to a file elsewhere";

        /// <summary>Reads the metadata and returns whether ILSpy may read the file.</summary>
        private bool AddFacts(byte[] image, string? inBundle)
        {
            var facts = AssemblyFacts.Read(image);
            _types.AddRange(facts.Types.Take(AssemblyFacts.MaxTypes - _types.Count));
            _imports.AddRange(facts.Imports.Take(AssemblyFacts.MaxImports - _imports.Count));
            _typeTotal += facts.TypeTotal;
            _importTotal += facts.ImportTotal;
            _addresses.Add(NativeArtifactExtractor.ExtractUrls(facts.Strings, inBundle is null ? info.Path : inBundle + ".dll"));
            List<string> limits = ["P/Invoke declarations can be called; they need not be.", "Constants and attribute values are not among the texts."];
            if (facts.Damage is { } damage)
            {
                var what = $"{(inBundle is null ? "Its" : inBundle + ".dll: its")} .NET metadata is damaged or protected ({damage}), so types, P/Invoke declarations and addresses can be missing.";
                AddLimitation(what);
                limits.Add(what);
                _unknowns.Add(new ResidualUnknown
                {
                    Id = $"dotnet-metadata-{inBundle ?? _name}",
                    Question = $"What else is in {inBundle ?? _name}? Its .NET metadata could not be read to the end.",
                    Source = MetadataProvider,
                    Context = info.Path,
                    SuggestedAction = "Look for a protector or obfuscator that changed the file, or get an undamaged copy.",
                });
            }
            _evidence.Add(NewEvidence(EvidenceKind.Observation, MetadataProvider, inBundle is null ? "metadata tables and text heap" : $"metadata of {inBundle}.dll inside the file",
                facts.Damage is null ? ConfidenceLevel.High : ConfidenceLevel.Medium, limits));
            return !facts.HasPathAsReference;
        }

        // ------------------------------------------------------------------ Source

        private string InProject(string relative) => Path.GetFullPath(Path.Combine(options.ProjectDirectory, relative));

        /// <summary>A folder that an earlier run made for the same bytes. The one of the installed version comes first.</summary>
        private string? FindSource()
        {
            var parent = InProject(FileFolder);
            if (!Directory.Exists(parent))
                return null;
            var current = ContentPrefix + options.Ilspy?.Version;
            return Directory.EnumerateDirectories(parent, ContentPrefix + "*").Select(d => Path.GetFileName(d))
                .OrderBy(d => d == current ? 0 : 1).ThenByDescending(d => d, StringComparer.Ordinal)
                .Select(d => FileFolder + d).FirstOrDefault();
        }

        /// <summary>Makes the folder with <paramref name="fill"/>. When that fails, <paramref name="earlier"/> stays in use.</summary>
        private async Task<(string? Folder, string? Problem)> MakeAsync(string? earlier, string? refusal, Func<IlspyTool, string, string, CancellationToken, Task<string?>> fill, CancellationToken ct)
        {
            var problem = refusal ?? (options.Ilspy is null ? options.NoToolReason : null);
            if (problem is not null)
                return (earlier, problem);
            var tool = options.Ilspy!;
            using var work = new RunDirectory(InProject("native/work"));
            var made = Path.Combine(work.FullPath, "source");
            Directory.CreateDirectory(made);
            problem = await fill(tool, work.FullPath, made, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (problem is not null)
                return (earlier, problem);

            var folder = FileFolder + ContentPrefix + tool.Version;
            Directory.CreateDirectory(InProject(FileFolder));
            if (Directory.Exists(InProject(folder)))
                await MoveAsync(InProject(folder), Path.Combine(work.FullPath, "replaced"), ct).ConfigureAwait(false);
            await MoveAsync(made, InProject(folder), ct).ConfigureAwait(false);
            return (folder, null);
        }

        /// <summary>Windows refuses to move a folder while a virus scanner reads a file in it, which is over in a moment.</summary>
        private static async Task MoveAsync(string from, string to, CancellationToken ct)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    Directory.Move(from, to);
                    return;
                }
                catch (Exception ex) when (attempt < 40 && ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
            }
        }

        private Task<string?> DecompileFileAsync(IlspyTool tool, string work, string target, CancellationToken ct) =>
            DecompileAsync(tool, path, options.ReferenceDirectory, Path.Combine(work, "raw"), target, ct);

        /// <summary>Returns what went wrong, or null.</summary>
        private async Task<string?> DecompileAsync(IlspyTool tool, string assembly, string? references, string raw, string target, CancellationToken ct)
        {
            Directory.CreateDirectory(raw);
            List<string> arguments = [IlspyTool.NoUpdateCheck, "-p", "-o", raw];
            if (references is not null)
                arguments.AddRange(["-r", references]);
            arguments.Add(assembly);
            if (await RunAsync(tool, arguments, raw, ct).ConfigureAwait(false) is { } problem)
                return problem;

            // Resources and the project file stay behind: building a project from a hostile file can run commands.
            var files = Directory.EnumerateFiles(raw, "*.cs", SearchOption.AllDirectories).ToList();
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var destination = Path.Combine(target, Path.GetRelativePath(raw, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(file, destination);
            }
            return files.Count > 0 ? null : "ilspycmd wrote no C# files";
        }

        private async Task<string?> RunAsync(IlspyTool tool, IReadOnlyList<string> arguments, string output, CancellationToken ct)
        {
            var run = await tool.Runner.RunAsync(arguments, output, options.Timeout, ct).ConfigureAwait(false);
            return run.Failure ?? (run.ExitCode == 0 ? null : $"ilspycmd failed with exit code {run.ExitCode}: {IlspyTool.FirstLine(run)}");
        }

        /// <summary>
        /// Unpacks the bundle and keeps the assemblies of the application, each with its source in a folder of its name.
        /// The one that <c>&lt;name&gt;.runtimeconfig.json</c> names is the main one.
        /// </summary>
        private async Task<string?> UnpackAsync(IlspyTool tool, string work, string target, CancellationToken ct)
        {
            var dump = Path.Combine(work, "dump");
            Directory.CreateDirectory(dump);
            if (await RunAsync(tool, [IlspyTool.NoUpdateCheck, "-d", "-o", dump, path], dump, ct).ConfigureAwait(false) is { } problem)
                return problem;
            var main = Directory.EnumerateFiles(dump, "*.runtimeconfig.json").Select(f => Path.GetFileName(f)[..^".runtimeconfig.json".Length]).Order(StringComparer.Ordinal).FirstOrDefault();
            var assemblies = Directory.EnumerateFiles(dump, "*.dll", SearchOption.AllDirectories)
                .Where(f => IsMain(f) || !IsFrameworkName(f))
                .Where(IsDotNet)
                .OrderBy(f => IsMain(f) ? 0 : 1).ThenBy(f => f, StringComparer.Ordinal)
                .ToList();
            if (assemblies.Count == 0)
                return "ilspycmd found no assembly of the application in it";

            var kept = 0;
            string? firstProblem = null;
            foreach (var assembly in assemblies.DistinctBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Take(MaxBundleAssemblies))
            {
                var name = Path.GetFileNameWithoutExtension(assembly);
                var copy = Path.Combine(target, name + ".dll");
                File.Copy(assembly, copy);
                if (AssemblyFacts.Read(await File.ReadAllBytesAsync(copy, ct).ConfigureAwait(false)).HasPathAsReference)
                    continue;
                var made = Path.Combine(work, "made", name);
                var failed = await DecompileAsync(tool, assembly, dump, Path.Combine(work, "raw", name), made, ct).ConfigureAwait(false);
                firstProblem ??= failed;
                if (failed is not null)
                    continue;
                Directory.Move(made, Path.Combine(target, name));
                kept++;
            }
            if (kept == 0 && firstProblem is not null)
                return firstProblem;
            var all = Directory.EnumerateFiles(dump, "*.dll", SearchOption.AllDirectories).Count();
            var read = Directory.EnumerateFiles(target, "*.dll").Count();
            if (all > read)
                await File.WriteAllTextAsync(Path.Combine(target, LeftOutFile), $"{all - read} of the {all} libraries packed inside were not read: parts of .NET, native libraries, or over the limit of {MaxBundleAssemblies}.", ct).ConfigureAwait(false);
            return null;

            bool IsMain(string file) => main is not null && Path.GetFileNameWithoutExtension(file).Equals(main, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsDotNet(string file)
        {
            using var stream = File.OpenRead(file);
            return AppFileClassifier.Classify(stream, Path.GetFileName(file)).Kind == AppFileKind.DotNet;
        }

        private async Task ReadSourceAsync(string folder, CancellationToken ct)
        {
            var root = InProject(folder);
            long total = 0;
            var calls = _addresses.Calls;
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.cs", SearchOption.AllDirectories).OrderBy(f => f.FullName, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                _sourceFiles++;
                if (file.Length > MaxSourceFile || (total += file.Length) > MaxSource)
                {
                    _unreadFiles++;
                    continue;
                }
                var source = await File.ReadAllTextAsync(file.FullName, ct).ConfigureAwait(false);
                if (source.Contains("ICSharpCode.Decompiler.DecompilerException", StringComparison.Ordinal))
                    _incompleteFiles++;
                _addresses.Add(CSharpHttpExtractor.Extract(source, Path.GetRelativePath(root, file.FullName).Replace('\\', '/')));
            }

            List<string> limits = ["Decompiled source is a reconstruction: comments and some names are lost, and it need not compile."];
            if (_incompleteFiles > 0)
                limits.Add($"ILSpy could not decompile a part of {_incompleteFiles} of {_sourceFiles} source files; they say where.");
            if (_unreadFiles > 0)
                limits.Add($"{_unreadFiles} of {_sourceFiles} source files were too large to be searched for addresses.");
            _limitations.AddRange(limits);
            _evidence.Add(NewEvidence(EvidenceKind.Derivation, IlspyProvider, $"ilspycmd {folder[(folder.LastIndexOf('-') + 1)..]}, {_sourceFiles} C# files",
                _incompleteFiles > 0 ? ConfidenceLevel.Medium : ConfidenceLevel.High, limits));
            if (_addresses.Calls > calls)
            {
                _evidence.Add(NewEvidence(EvidenceKind.Inference, CallProvider, $"{_addresses.Calls - calls} calls and routes in the C# source", ConfidenceLevel.Medium,
                    ["The HTTP method is taken from the name of the called method or attribute", "A path without a server belongs to a base address that is set elsewhere", "Static only: not observed at run time"]));
            }
        }

        // ------------------------------------------------------------------ Result

        private Evidence NewEvidence(EvidenceKind kind, string provider, string location, ConfidenceLevel confidence, IReadOnlyList<string> limitations) => new()
        {
            Kind = kind,
            Provider = provider,
            Artifact = info.Path,
            ArtifactSha256 = info.Sha256,
            Location = location,
            Confidence = confidence,
            Limitations = limitations,
        };

        /// <summary>Stores the text without paths of this computer, and keeps the full one for the console.</summary>
        private void AddLimitation(string text)
        {
            _limitations.Add(Hide(text));
            _full.Add(text);
        }

        private string Hide(string text) => LocalPaths.Hide(text, path, options.ProjectDirectory, options.ReferenceDirectory, options.Ilspy?.Runner.ExecutablePath);

        private NativeBinaryInfo Finish(string? folder, string? problem, string what)
        {
            var hints = problem is null ? string.Empty : options.Ilspy is null ? $" {IlspyLocator.InstallHint}." : string.Empty;
            if (folder is null)
            {
                AddLimitation($"{what}: {problem}.{hints}");
                _unknowns.Add(new ResidualUnknown
                {
                    Id = $"dotnet-source-{_name}",
                    Question = $"What does the .NET code of {_name} do? {what}: {Hide(problem!)}.",
                    Source = IlspyProvider,
                    Context = info.Path,
                    SuggestedAction = options.Ilspy is null ? $"{IlspyLocator.InstallHint}. Then run `prybar native analyze --app` again." : "Open the file in ILSpy, or run `prybar native analyze --app` again with a higher --ilspy-timeout.",
                });
                _evidence.Add(NewEvidence(EvidenceKind.Unknown, IlspyProvider, "C# source", ConfidenceLevel.Low, [Hide($"{what}: {problem}.")]));
            }
            else if (problem is not null)
            {
                AddLimitation($"The C# source is from an earlier run on the same bytes; the last run did not make it again: {problem}.");
            }
            if (_typeTotal > _types.Count)
                AddLimitation($"Only {_types.Count} of {_typeTotal} types are stored; the source has all of them.");
            if (_importTotal > _imports.Count)
                AddLimitation($"Only {_imports.Count} of {_importTotal} P/Invoke declarations are stored.");
            var urls = _addresses.Best();
            if (_addresses.Total > FoundAddresses.MaxStored)
                AddLimitation($"Only {FoundAddresses.MaxStored} of {_addresses.Total}{(_addresses.IsFull ? " or more" : string.Empty)} addresses are stored.");

            var full = new Dictionary<string, string>(info.Engine?.FullMessages ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            foreach (var text in _full.Where(t => Hide(t) != t))
                full.TryAdd(Hide(text), text);
            var known = urls.Select(u => u.Url).ToHashSet(StringComparer.Ordinal);
            var limitations = info.Limitations.Concat(_limitations).Distinct(StringComparer.Ordinal).ToList();
            return info with
            {
                Types = _types,
                TypeTotal = _typeTotal,
                Imports = [.. info.Imports, .. _imports],
                NeededLibraries = info.NeededLibraries.Union(_imports.Select(i => i.Library!), StringComparer.OrdinalIgnoreCase).ToList(),
                Urls = [.. urls, .. info.Urls.Where(u => !known.Contains(u.Url))],
                SourceFolder = folder,
                SourceFileCount = _sourceFiles,
                Providers = info.Providers.Union(_evidence.Where(e => e.Kind != EvidenceKind.Unknown).Select(e => e.Provider), StringComparer.Ordinal).ToList(),
                Evidence = [.. info.Evidence, .. _evidence],
                Unknowns = [.. info.Unknowns, .. _unknowns],
                Limitations = limitations,
                Engine = (info.Engine ?? new EngineReport(EngineOutcome.NotRun, [])) with { FullMessages = full },
            };
        }
    }
}
