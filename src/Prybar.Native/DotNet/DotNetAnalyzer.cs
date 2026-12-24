using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Native.Extractors;

namespace Prybar.Native.DotNet;

public sealed record DotNetOptions
{
    /// <summary>Null when it is missing or not wanted; <see cref="NoToolReason"/> says which.</summary>
    public IlspyTool? Ilspy { get; init; }
    public string NoToolReason { get; init; } = "ilspycmd was not found";

    /// <summary>What the user can do to get the source, when that is not to install ilspycmd.</summary>
    public string? NextStep { get; init; }

    /// <summary>For one ilspycmd process.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
    public bool UseCache { get; init; } = true;
    public required string ProjectDirectory { get; init; }

    /// <summary>At most this many libraries of a program that is packed into one file are read.</summary>
    public int MaxPacked { get; init; } = DefaultMaxPacked;
    public const int DefaultMaxPacked = 25;

    /// <summary>Where the file was copied from: ILSpy looks up types of other assemblies there.</summary>
    public string? ReferenceDirectory { get; init; }

    /// <summary>Why there is no <see cref="ReferenceDirectory"/>, when there should be one; a sentence for the limitations.</summary>
    public string? NoReferencesReason { get; init; }

    /// <summary>Keeps its answers, so one object serves all files of a run.</summary>
    internal ReferenceFolders Folders { get; init; } = new();
}

/// <summary>
/// Says whether ILSpy may look for referenced assemblies in a folder. It follows the references of the files that it finds
/// there too, so one file with a path as a reference makes the whole folder unsafe.
/// </summary>
internal sealed class ReferenceFolders
{
    private readonly Dictionary<string, bool> _known = new(StringComparer.Ordinal);

    public bool IsSafe(string folder)
    {
        if (!_known.TryGetValue(folder, out var isSafe))
            _known[folder] = isSafe = !Directory.EnumerateFiles(folder).Where(IsProgramFile).Any(f => File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint) || AssemblyFacts.CanLeadElsewhere(f));
        return isSafe;
    }

    public static bool IsProgramFile(string path) => Path.GetExtension(path).ToUpperInvariant() is ".DLL" or ".EXE" or ".WINMD";
}

/// <summary>
/// Analyzes .NET files. Types, P/Invoke declarations and texts are read from the metadata. The C# source comes from
/// ilspycmd and stays in the project, in a folder named after the content of the file, which is also the cache.
/// </summary>
public static partial class DotNetAnalyzer
{
    public const string MetadataProvider = "dotnet-metadata";
    public const string IlspyProvider = "ilspycmd";
    /// <summary>The start of the limitation that says why.</summary>
    public const string NoSource = "The C# source was not made";

    internal const string CallProvider = "csharp-http-calls";

    /// <summary>Folder for decompiled source, relative to the project.</summary>
    public const string SourceFolder = "native/source/";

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

    /// <summary>The full name of the type with which a .NET program starts, from its metadata. Null when it does not say or cannot be read.</summary>
    public static string? EntryTypeOf(byte[] image) => AssemblyFacts.EntryTypeOf(image);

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
        try
        {
            return await new Run(path, info, options).AnalyzeFileAsync(image, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A problem with the source must not lose the facts.
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
#pragma warning restore CA1031
        {
            return new Run(path, info, options).WithoutSource(image, ex);
        }
    }

    /// <summary>Adds what the .NET files inside a single-file program show to the results of its native part.</summary>
    public static async Task<NativeBinaryInfo> AddBundleAsync(string path, NativeBinaryInfo native, DotNetOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            return await new Run(path, native, options).AnalyzeBundleAsync(ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A problem with the .NET part must not lose the native one.
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
#pragma warning restore CA1031
        {
            return new Run(path, native, options).WithoutSource(null, ex);
        }
    }

    /// <summary>Deletes the source of files that changed or are gone. Only folders that Prybar named itself are touched.</summary>
    public static void RemoveUnusedSource(string projectDirectory, IEnumerable<NativeBinaryInfo> binaries)
    {
        var root = Path.Combine(projectDirectory, SourceFolder);
        if (!Directory.Exists(root))
            return;
        var used = binaries.Select(b => b.SourceFolder).OfType<string>().Select(f => string.Join('/', f.Split('/').Take(4))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateDirectories(root, "*", options).ToList())
        {
            foreach (var folder in Directory.EnumerateDirectories(file, "*", options).Where(d => OwnFolder().IsMatch(Path.GetFileName(d))).ToList())
            {
                if (!used.Contains($"{SourceFolder}{Path.GetFileName(file)}/{Path.GetFileName(folder)}"))
                    TryDelete(folder, recursive: true);
            }
            if (!Directory.EnumerateFileSystemEntries(file).Any())
                TryDelete(file, recursive: false);
        }
    }

    private static void TryDelete(string folder, bool recursive)
    {
        try
        {
            Directory.Delete(folder, recursive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use; the next run tries again.
        }
    }

    [GeneratedRegex(@"^[0-9a-f]{16}-[0-9]", RegexOptions.CultureInvariant)]
    private static partial Regex OwnFolder();

    private sealed class Run(string path, NativeBinaryInfo info, DotNetOptions options)
    {
        private readonly List<Evidence> _evidence = [];
        private readonly List<string> _limitations = [];
        private readonly List<string> _full = [];
        private readonly List<ResidualUnknown> _unknowns = [];
        private readonly List<CodeType> _types = [];
        private readonly List<NativeSymbol> _imports = [];
        private readonly List<string> _unread = [];
        private readonly List<DotNetAssembly> _assemblies = [];
        private readonly HashSet<string> _loaded = new(StringComparer.Ordinal);
        private readonly FoundAddresses _addresses = new();
        private readonly string _name = Path.GetFileName(path);
        private int _typeTotal;
        private int _importTotal;
        private int _sourceFiles;
        private int _incompleteFiles;
        private int _unreadFiles;
        private int _references;

        /// <summary>Whether <see cref="_loaded"/> has every text with a slash that the code loads.</summary>
        private bool _isLoadedComplete = true;

        /// <summary>Relative to the project: one folder per file name, and in it one per content and version.</summary>
        private string FileFolder => $"{SourceFolder}{_name}/";
        private string ContentPrefix => info.Sha256[..16] + "-";

        /// <summary>For an error that nothing else caught.</summary>
        public NativeBinaryInfo WithoutSource(byte[]? image, Exception error)
        {
            if (image is not null)
                AddFacts(image, null);
            return Finish(null, Describe(error), image is null ? NoBundle : NoSource);
        }

        private static string Describe(Exception error) => $"{error.GetType().Name}: {error.Message.TrimEnd('.')}";

        private const string NoBundle = "The .NET code packed inside was not read";

        public async Task<NativeBinaryInfo> AnalyzeFileAsync(byte[] image, CancellationToken ct)
        {
            if (CosturaReader.Names(image) is { Count: > 0 } packed)
                return await AnalyzePackedAsync(image, packed, AssemblyFacts.Read(image).MayLeadElsewhere ? UnsafeReference : null, ct).ConfigureAwait(false);
            var isSafe = AddFacts(image, null);
            var folder = FindSource();
            string? problem = null;
            if (folder is null || !options.UseCache)
                (folder, problem) = await MakeAsync(folder, isSafe ? null : UnsafeReference, DecompileFileAsync, ct).ConfigureAwait(false);
            if (folder is not null)
            {
                if (Path.Combine(InProject(folder), LimitationFile) is var stored && File.Exists(stored))
                    _withoutReferences = await File.ReadAllTextAsync(stored, ct).ConfigureAwait(false);
                await ReadSourceAsync(folder, InProject(folder), ct).ConfigureAwait(false);
            }
            return Finish(folder, problem, NoSource);
        }

        public Task<NativeBinaryInfo> AnalyzeBundleAsync(CancellationToken ct) =>
            AnalyzePackedAsync(null, [], options.Ilspy is { CanUnpack: false } old ? $"ilspycmd {old.Version} is too old to unpack it (9 or later is needed)" : null, ct);

        /// <param name="image">A .NET program with libraries in its resources; null for a bundle, which ilspycmd unpacks.</param>
        /// <param name="names">The names of these libraries.</param>
        /// <param name="refusal">Why it may or can not be unpacked.</param>
        /// <param name="ct">Cancels the analysis.</param>
        private async Task<NativeBinaryInfo> AnalyzePackedAsync(byte[]? image, IReadOnlyList<string> names, string? refusal, CancellationToken ct)
        {
            var folder = FindSource(d => PackedContents.Read(d) is not null);
            string? problem = null;
            // A higher limit reads more than is stored.
            if (folder is null || !options.UseCache || PackedContents.Read(InProject(folder)) is { OverLimit.Count: > 0 } less && less.Limit < options.MaxPacked)
                (folder, problem) = await MakeAsync(folder, refusal, (tool, work, target, token) => UnpackAsync(tool, image, work, target, token), ct).ConfigureAwait(false);
            if (folder is null)
            {
                if (image is not null)
                    AddFacts(image, null);
                AddUnread(names, "their code can only be read together with the source", 0);
                return Finish(null, problem, image is null ? NoBundle : NoSource);
            }

            var root = InProject(folder);
            var contents = PackedContents.Read(root)!;
            foreach (var assembly in contents.Assemblies)
            {
                var isFileItself = image is not null && assembly.Name.Equals(_name, StringComparison.OrdinalIgnoreCase);
                var isSafe = AddFacts(await File.ReadAllBytesAsync(Path.Combine(root, PackedContents.AssemblyFolder, assembly.File), ct).ConfigureAwait(false), isFileItself ? null : assembly.Name);
                if (assembly.Problem is null && isSafe)
                    continue;
                var what = isSafe ? $"ilspycmd could not decompile it when the program was unpacked (--no-cache tries again): {assembly.Problem}" : $"{UnsafeReference}, so its C# source was not made";
                AddLimitation($"{assembly.Name}: {what}.");
                if (contents.HasMain && assembly == contents.Assemblies[0])
                    AddQuestion("dotnet-source", $"What does the .NET code of {assembly.Name} do? {NoSource}: {what}.", "Open the file in ILSpy, or run the same `prybar native analyze` command again with --no-cache.");
            }
            if (contents.PartsOfDotNet > 0)
                AddLimitation($"{contents.PartsOfDotNet} files packed inside were not read, because they are parts of .NET itself or translations.");
            AddUnread(contents.OverLimit, $"over the limit of {contents.Limit}; raise --max-packed", contents.Limit + contents.OverLimit.Count);
            AddUnread(contents.Unreadable, "native code or damaged", 0);
            folder += "/" + PackedContents.SourceFolder;
            await ReadSourceAsync(folder, InProject(folder), ct).ConfigureAwait(false);
            return Finish(folder, problem, NoBundle);
        }

        /// <param name="names">The libraries.</param>
        /// <param name="reason">Why they were not read.</param>
        /// <param name="enough">The limit that would include them; 0 when the limit is not the reason.</param>
        private void AddUnread(IReadOnlyList<string> names, string reason, int enough)
        {
            const int Shown = 40;
            if (names.Count == 0)
                return;
            _unread.AddRange(names);
            var list = $"{names.Count} {(names.Count == 1 ? "library" : "libraries")} packed inside {(names.Count == 1 ? "was" : "were")} not read ({reason}): {string.Join(", ", names.Take(Shown))}{(names.Count > Shown ? $" and {names.Count - Shown} more" : string.Empty)}";
            AddLimitation(list + ".");
            AddQuestion(names.Count == _unread.Count ? "dotnet-packed" : "dotnet-packed-more", $"What do these parts of {_name} do? {list}.",
                enough > 0 ? $"Run the same `prybar native analyze` command again with `--max-packed {enough}`."
                    : options.Ilspy is null ? options.NextStep ?? $"{IlspyLocator.InstallHint}. Then run the same `prybar native analyze` command again." : "Take these files out of the program with ILSpy, and analyze their folder with `prybar native analyze --app` in a project of its own.");
        }

        private void AddQuestion(string id, string question, string action) => _unknowns.Add(new ResidualUnknown
        {
            Id = $"{id}-{_name}",
            Question = Hide(question),
            Source = IlspyProvider,
            Context = info.Path,
            SuggestedAction = action,
        });

        /// <summary>A folder name that Windows accepts, for the source of an assembly.</summary>
        private static string SourceName(string assembly) =>
            assembly.Length > 0 && assembly.TrimEnd('.', ' ') == assembly && !AppInventoryScanner.IsDeviceName(assembly) ? assembly
            : $"{assembly.TrimEnd('.', ' ')}_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(assembly)))[..8]}".Insert(0, "_");

        private const string UnsafeReference = "a name in its list of referenced files holds a path or could not be checked, which could lead ILSpy to a file elsewhere";

        /// <summary>Reads the metadata and returns whether ILSpy may read the file.</summary>
        private bool AddFacts(byte[] image, string? inBundle)
        {
            var facts = AssemblyFacts.Read(image);
            _types.AddRange(facts.Types.Take(AssemblyFacts.MaxTypes - _types.Count));
            _imports.AddRange(facts.Imports.Take(AssemblyFacts.MaxImports - _imports.Count));
            _typeTotal += facts.TypeTotal;
            _importTotal += facts.ImportTotal;
            _addresses.Add(NativeArtifactExtractor.ExtractUrls(facts.Strings, inBundle ?? info.Path));
            AddAssembly(facts);
            List<string> limits = ["P/Invoke declarations can be called; they need not be.", "Constants and attribute values are not among the texts.", "References name the versions that the file was built against; the application can come with others."];
            if (facts.Damage is { } damage)
            {
                var what = $"{(inBundle is null ? "Its" : inBundle + ": its")} .NET metadata is damaged or protected ({damage}), so types, P/Invoke declarations and addresses can be missing.";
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
            _evidence.Add(NewEvidence(EvidenceKind.Observation, MetadataProvider, inBundle is null ? "metadata tables and text heap" : $"metadata of {inBundle} inside the file",
                facts.Damage is null ? ConfidenceLevel.High : ConfidenceLevel.Medium, limits));
            return !facts.MayLeadElsewhere;
        }

        private void AddAssembly(AssemblyFacts facts)
        {
            if (facts.Paths is { } paths && facts.Damage is null)
                _loaded.UnionWith(paths);
            else
                _isLoadedComplete = false;
            if (facts.Assembly is not { } assembly)
                return;
            // Many packed files with long lists would make the stored data very large.
            var kept = assembly.References.Take(MaxReferences - _references).ToList();
            _references += kept.Count;
            _assemblies.Add(assembly with { References = kept });
        }

        private const int MaxReferences = 3_000;

        // ------------------------------------------------------------------ Source

        private string InProject(string relative) => Path.GetFullPath(Path.Combine(options.ProjectDirectory, relative));

        /// <summary>A folder that an earlier run made for the same bytes. The one of the installed version comes first.</summary>
        private string? FindSource(Func<string, bool>? isComplete = null)
        {
            var parent = InProject(FileFolder);
            if (!Directory.Exists(parent))
                return null;
            var current = ContentPrefix + options.Ilspy?.Version;
            return Directory.EnumerateDirectories(parent, ContentPrefix + "*").Where(d => isComplete?.Invoke(d) != false).Select(d => Path.GetFileName(d))
                .OrderBy(d => d == current ? 0 : 1).ThenByDescending(d => d, StringComparer.Ordinal)
                .Select(d => FileFolder + d).FirstOrDefault();
        }

        /// <summary>Makes the folder with <paramref name="fill"/>. When that fails, <paramref name="earlier"/> stays in use.</summary>
        private async Task<(string? Folder, string? Problem)> MakeAsync(string? earlier, string? refusal, Func<IlspyTool, string, string, CancellationToken, Task<string?>> fill, CancellationToken ct)
        {
            var problem = refusal ?? (options.Ilspy is null ? options.NoToolReason : null);
            if (problem is not null)
                return (earlier, problem);
            try
            {
                return await MakeWithToolAsync(options.Ilspy!, earlier, fill, ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Without source the facts still count, and the reason is recorded.
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
#pragma warning restore CA1031
            {
                return (earlier, Describe(ex));
            }
        }

        private async Task<(string? Folder, string? Problem)> MakeWithToolAsync(IlspyTool tool, string? earlier, Func<IlspyTool, string, string, CancellationToken, Task<string?>> fill, CancellationToken ct)
        {
            using var work = new RunDirectory(InProject("native/work"));
            var made = Path.Combine(work.FullPath, "source");
            Directory.CreateDirectory(made);
            var problem = await fill(tool, work.FullPath, made, ct).ConfigureAwait(false);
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

        private async Task<string?> DecompileFileAsync(IlspyTool tool, string work, string target, CancellationToken ct)
        {
            // ILSpy also looks next to the file, where the copies of other files are, so it gets a folder of its own.
            var own = Path.Combine(work, "input", _name);
            Directory.CreateDirectory(Path.GetDirectoryName(own)!);
            File.Copy(path, own);
            var references = options.ReferenceDirectory;
            string? limitation = null;
            if (references is not null && !options.Folders.IsSafe(references))
            {
                references = null;
                limitation = "ILSpy did not look at the other files of the application, because one of them refers to a file by a path or could not be checked. The source is less exact; when that file is replaced or gone, --no-cache makes the source again.";
            }
            else if (references is null)
            {
                limitation = options.NoReferencesReason;
            }
            var problem = await DecompileAsync(tool, own, references, Path.Combine(work, "raw"), target, ct).ConfigureAwait(false);
            if (problem is null && limitation is not null)
                await File.WriteAllTextAsync(Path.Combine(target, LimitationFile), limitation, ct).ConfigureAwait(false);
            return problem;
        }

        /// <summary>Stands next to source that was made without the other files, because later runs use that source again.</summary>
        private const string LimitationFile = "limitation.txt";

        /// <summary>Says that the source in use was made without the other files, and why.</summary>
        private string? _withoutReferences;

        /// <summary>Returns what went wrong, or null.</summary>
        private async Task<string?> DecompileAsync(IlspyTool tool, string assembly, string? references, string raw, string target, CancellationToken ct)
        {
            Directory.CreateDirectory(raw);
            List<string> arguments = [.. tool.Always, "-p", "-o", raw];
            if (references is not null)
                arguments.AddRange(["-r", references]);
            arguments.Add(assembly);
            if (await RunAsync(tool, arguments, raw, ct).ConfigureAwait(false) is { } problem)
                return problem;

            // Resources and the project file stay behind: building a project from a hostile file can run commands.
            // A resource can have the name of a source file, and only the project file tells them apart.
            if (ReadResources(raw) is not { } resources)
                return "ilspycmd wrote no project file that can be read, so its source files cannot be told from the resources";
            var files = Directory.EnumerateFiles(raw, "*.cs", SearchOption.AllDirectories).Where(f => !resources.Contains(Path.GetFullPath(f))).ToList();
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var destination = Path.Combine(target, Path.GetRelativePath(raw, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(file, destination);
            }
            return files.Count > 0 ? null : "ilspycmd wrote no C# files";
        }

        /// <summary>The files that the project file lists as anything but source; null without a readable project file.</summary>
        private static HashSet<string>? ReadResources(string raw)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projects = Directory.EnumerateFiles(raw, "*.csproj").ToList();
            foreach (var project in projects)
            {
                try
                {
                    foreach (var item in XDocument.Load(project).Descendants().Where(e => e.Name.LocalName is not ("Compile" or "Reference" or "PackageReference")))
                    {
                        if (item.Attribute("Include")?.Value is not { Length: > 0 } name || name.Contains('\0', StringComparison.Ordinal))
                            continue;
                        found.Add(Path.GetFullPath(Path.Combine(raw, name.Replace('\\', '/'))));
                        found.Add(Path.GetFullPath(Path.Combine(raw, Uri.UnescapeDataString(name).Replace('\\', '/').Replace("\0", string.Empty, StringComparison.Ordinal))));
                    }
                }
                catch (XmlException)
                {
                    return null;
                }
            }
            return projects.Count == 0 ? null : found;
        }

        private async Task<string?> RunAsync(IlspyTool tool, IReadOnlyList<string> arguments, string output, CancellationToken ct)
        {
            var run = await tool.Runner.RunAsync(arguments, output, options.Timeout, ct).ConfigureAwait(false);
            return run.Failure ?? (run.ExitCode == 0 ? null : $"ilspycmd failed with exit code {run.ExitCode}: {IlspyTool.FirstLine(run)}");
        }

        /// <summary>
        /// Unpacks the program and keeps the assemblies that say most about it, each with its source in a folder of its own.
        /// In a bundle, the one that <c>&lt;name&gt;.runtimeconfig.json</c> names is the main one.
        /// </summary>
        private async Task<string?> UnpackAsync(IlspyTool tool, byte[]? image, string work, string target, CancellationToken ct)
        {
            var dump = Path.Combine(work, "dump");
            Directory.CreateDirectory(dump);
            string? main;
            IReadOnlyList<string> damaged = [];
            if (image is not null)
            {
                damaged = CosturaReader.Unpack(image, dump, ct);
                main = Path.Combine(dump, _name);
                await File.WriteAllBytesAsync(main, image, ct).ConfigureAwait(false);
            }
            else
            {
                if (await RunAsync(tool, [.. tool.Always, "-d", "-o", dump, path], dump, ct).ConfigureAwait(false) is { } problem)
                    return problem;
                main = Directory.EnumerateFiles(dump, "*.runtimeconfig.json").Order(StringComparer.Ordinal).Select(f => f[..^".runtimeconfig.json".Length] + ".dll").FirstOrDefault(File.Exists);
            }
            var all = Directory.EnumerateFiles(dump, "*", SearchOption.AllDirectories).Where(ReferenceFolders.IsProgramFile).ToList();
            var types = PackedLibraries.LibraryTypes(dump);
            var own = Checked(all).Where(f => f == main || !DotNetParts.IsPartOrTranslation(f, types.GetValueOrDefault(Path.GetFileNameWithoutExtension(f)))).ToList();
            var assemblies = PackedLibraries.Order(main, Checked(own).Where(IsDotNet), types, ct);
            if (assemblies.Count == 0)
                return "ilspycmd found no assembly of the application in it";

            var assemblyFolder = Directory.CreateDirectory(Path.Combine(target, PackedContents.AssemblyFolder)).FullName;
            var sourceFolder = Directory.CreateDirectory(Path.Combine(target, PackedContents.SourceFolder)).FullName;
            // ILSpy looks for references here, and a list of dependencies can name paths too.
            var isUnsafe = Checked(Directory.EnumerateFiles(dump, "*", SearchOption.AllDirectories))
                .Where(f => f.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) || (ReferenceFolders.IsProgramFile(f) && AssemblyFacts.CanLeadElsewhere(f)))
                .ToHashSet(StringComparer.Ordinal);

            var chosen = assemblies.Take(options.MaxPacked).ToList();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var kept = new List<PackedContents.Assembly>();
            foreach (var assembly in Checked(chosen))
            {
                var name = Path.GetFileNameWithoutExtension(assembly);
                for (var n = 2; !names.Add(name); n++)
                    name = $"{Path.GetFileNameWithoutExtension(assembly)}_{n}";
                kept.Add(new(Path.GetFileName(assembly), name + ".dll", null));
                File.Copy(assembly, Path.Combine(assemblyFolder, name + ".dll"));
            }
            foreach (var file in isUnsafe)
                File.Delete(file);
            for (var i = 0; i < chosen.Count; i++)
            {
                if (isUnsafe.Contains(chosen[i]))
                    continue;
                var number = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var made = Path.Combine(work, "made", number);
                Directory.CreateDirectory(made);
                if (await DecompileAsync(tool, chosen[i], dump, Path.Combine(work, "raw", number), made, ct).ConfigureAwait(false) is { } failure)
                    kept[i] = kept[i] with { Problem = Hide(failure) };
                else
                    Directory.Move(made, Path.Combine(sourceFolder, SourceName(Path.GetFileNameWithoutExtension(kept[i].File))));
            }
            if (!Directory.EnumerateDirectories(sourceFolder).Any() && kept.Find(k => k.Problem is not null) is { } failed)
                return failed.Problem;
            await new PackedContents(options.MaxPacked, main is not null, kept, assemblies.Skip(chosen.Count).Select(InDump).ToList(), [.. own.Except(assemblies).Select(InDump), .. damaged], all.Count - own.Count).WriteAsync(target, ct).ConfigureAwait(false);
            return null;

            // A large program has hundreds of files, and Ctrl+C must not wait for all of them.
            IEnumerable<string> Checked(IEnumerable<string> files)
            {
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return file;
                }
            }

            string InDump(string file) => Path.GetRelativePath(dump, file).Replace('\\', '/');
        }

        private static bool IsDotNet(string file)
        {
            using var stream = File.OpenRead(file);
            return AppFileClassifier.Classify(stream, Path.GetFileName(file)).Kind == AppFileKind.DotNet;
        }

        private async Task ReadSourceAsync(string folder, string root, CancellationToken ct)
        {
            long total = 0;
            var calls = _addresses.Calls;
            var paths = 0;
            var constants = _isLoadedComplete ? new List<ExtractedUrl>() : null;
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
                var found = CSharpHttpExtractor.Extract(source, Path.GetRelativePath(root, file.FullName).Replace('\\', '/'), constants).ToList();
                paths += found.Count(u => u.HttpMethod is null && u.Url.StartsWith('/'));
                _addresses.Add(found);
            }
            var unused = 0;
            if (constants is not null)
            {
                var (used, joined) = LoadedTexts.Find(constants, _loaded);
                unused = constants.Select(c => c.Url).Except(used.Select(c => c.Url), StringComparer.Ordinal).Count();
                paths += used.Count + joined.Count;
                _addresses.Add(used);
                _addresses.Add(joined);
            }

            List<string> limits = ["Decompiled source is a reconstruction: comments and some names are lost, and it need not compile."];
            if (_incompleteFiles > 0)
                limits.Add($"ILSpy could not decompile a part of {_incompleteFiles} of {_sourceFiles} source files; they say where.");
            if (_unreadFiles > 0)
                limits.Add($"{_unreadFiles} of {_sourceFiles} source files were too large to be searched for addresses.");
            if (unused > 0)
                limits.Add($"{NumberOf(unused, "constant with a path is", "constants with paths are")} not among the addresses, because no use was recognized. The C# source has {(unused == 1 ? "it" : "them")}.");
            if (_withoutReferences is not null)
                limits.Add(_withoutReferences);
            _limitations.AddRange(limits);
            _evidence.Add(NewEvidence(EvidenceKind.Derivation, IlspyProvider, $"ilspycmd {folder.Split('/')[3][ContentPrefix.Length..]}, {_sourceFiles} C# files",
                _incompleteFiles > 0 ? ConfidenceLevel.Medium : ConfidenceLevel.High, limits));
            if (paths > 0)
            {
                _evidence.Add(NewEvidence(EvidenceKind.Inference, CallProvider, $"{paths} paths that seem to be sent to a server", ConfidenceLevel.Low,
                    ["Judged by the names of the variables and methods around them, so these need not be addresses and have no HTTP method"]));
            }
            if (_addresses.Calls > calls)
            {
                _evidence.Add(NewEvidence(EvidenceKind.Inference, CallProvider, $"{_addresses.Calls - calls} calls and routes in the C# source", ConfidenceLevel.Medium,
                    ["The receiver is declared as an HTTP client in the same file, and the HTTP method is taken from the name of the called method or attribute", "A path without a server belongs to a base address that is set elsewhere", "Static only: not observed at run time"]));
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

        private static string NumberOf(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

        /// <summary>Stores the text without paths of this computer, and keeps the full one for the console.</summary>
        private void AddLimitation(string text)
        {
            _limitations.Add(Hide(text));
            _full.Add(text);
        }

        private string Hide(string text) => LocalPaths.Hide(text, path, options.ProjectDirectory, options.ReferenceDirectory, options.Ilspy?.Runner.ExecutablePath);

        private NativeBinaryInfo Finish(string? folder, string? problem, string what)
        {
            var hints = problem is null ? string.Empty : options.Ilspy is null ? $" {options.NextStep ?? IlspyLocator.InstallHint + "."}" : string.Empty;
            if (folder is null)
            {
                AddLimitation($"{what}: {problem}.{hints}");
                _unknowns.Add(new ResidualUnknown
                {
                    Id = $"dotnet-source-{_name}",
                    Question = $"What does the .NET code of {_name} do? {what}: {Hide(problem!)}.",
                    Source = IlspyProvider,
                    Context = info.Path,
                    SuggestedAction = options.Ilspy is null ? options.NextStep ?? $"{IlspyLocator.InstallHint}. Then run the same `prybar native analyze` command again." : "Open the file in ILSpy, or run the same `prybar native analyze` command again with a higher --ilspy-timeout.",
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
                Assemblies = _assemblies,
                SourceFolder = folder,
                SourceFileCount = _sourceFiles,
                UnreadLibraries = _unread,
                Providers = info.Providers.Union(_evidence.Where(e => e.Kind != EvidenceKind.Unknown).Select(e => e.Provider), StringComparer.Ordinal).ToList(),
                Evidence = [.. info.Evidence, .. _evidence],
                Unknowns = [.. info.Unknowns, .. _unknowns],
                Limitations = limitations,
                Engine = (info.Engine ?? new EngineReport(EngineOutcome.NotRun, [])) with { FullMessages = full },
            };
        }
    }
}

/// <summary>What was found in a program that is packed into one file. Stored next to the source, as <c>contents.json</c>.</summary>
/// <param name="Limit">The number of assemblies that could be read at most.</param>
/// <param name="HasMain">Whether the first assembly is the main one.</param>
/// <param name="Assemblies">Those that were read.</param>
/// <param name="OverLimit">Names of assemblies over the limit.</param>
/// <param name="Unreadable">Names of files that hold no .NET code or could not be unpacked.</param>
/// <param name="PartsOfDotNet">Number of files that belong to .NET itself, or are translations.</param>
internal sealed record PackedContents(int Limit, bool HasMain, IReadOnlyList<PackedContents.Assembly> Assemblies, IReadOnlyList<string> OverLimit, IReadOnlyList<string> Unreadable, int PartsOfDotNet)
{
    // Assemblies and source are apart, because one can have the name of the other.
    public const string AssemblyFolder = "assemblies";
    public const string SourceFolder = "source";
    private const string FileName = "contents.json";

    /// <param name="Name">Its name in the program.</param>
    /// <param name="File">Its name in the folder with the assemblies.</param>
    /// <param name="Problem">Why it has no source; null when it has, or when ILSpy was not asked.</param>
    internal sealed record Assembly(string Name, string File, string? Problem);

    public Task WriteAsync(string folder, CancellationToken ct) =>
        System.IO.File.WriteAllTextAsync(Path.Combine(folder, FileName), JsonSerializer.Serialize(this, NativeBinaryAnalyzer.JsonOptions), ct);

    /// <summary>Null when the folder is not complete.</summary>
    public static PackedContents? Read(string folder)
    {
        try
        {
            var contents = JsonSerializer.Deserialize<PackedContents>(System.IO.File.ReadAllText(Path.Combine(folder, FileName)), NativeBinaryAnalyzer.JsonOptions);
            return contents is { Assemblies.Count: > 0, OverLimit: not null, Unreadable: not null } && Directory.Exists(Path.Combine(folder, SourceFolder))
                && contents.Assemblies.All(a => System.IO.File.Exists(Path.Combine(folder, AssemblyFolder, Path.GetFileName(a.File)))) ? contents : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
