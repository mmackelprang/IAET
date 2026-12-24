using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Export;
using Prybar.Native;
using Prybar.Native.DotNet;
using Prybar.Specification.Facts;

namespace Prybar.Specification;

/// <summary>A copy of a file of the application, in which credentials are hidden.</summary>
/// <param name="File">Path of the copy inside <c>spec/evidence/</c>, with forward slashes.</param>
/// <param name="Assembly">The assembly or program that the file belongs to.</param>
/// <param name="OriginalSha256">Of the bytes of the original file. <c>program.txt</c> and the files in <c>libraries/</c> have none, so they have the hash of the program file that they describe.</param>
/// <param name="CopySha256">Of the bytes of the copy.</param>
/// <param name="BinarySha256">Of the analyzed program file that this was taken from.</param>
/// <param name="ChangedLines">The lines, counted from 1, whose text is not that of the original.</param>
public sealed record EvidenceFile(string File, string Assembly, string OriginalSha256, string CopySha256, string BinarySha256, IReadOnlyList<int> ChangedLines);

/// <summary>
/// Copies the decompiled source and the settings of one program to <c>spec/evidence/</c>, with credentials hidden. Agents
/// read nothing else, and every quote is checked against these copies, so each line keeps its number.
/// </summary>
public static partial class EvidenceCopies
{
    public const string IndexFile = "index.json";

    internal const string FolderName = "evidence";
    internal const string ProgramFile = "program.txt";
    internal const string LibrariesCopies = "libraries/";
    internal const string SettingsCopies = "settings/";
    internal const string SourceCopies = "source/";
    private const string SettingsFolder = "native/settings/";
    private const string Mark = "[REDACTED]";
    private const string Kept = "The earlier copies in spec/evidence were kept.";
    private const string AnalyzeAgain = "Run `prybar native analyze --program` again.";

    private const string About = "Copies in which credentials are hidden. Lines end with LF and keep the numbers of the original. "
        + "originalSha256 is the hash of the bytes of the original file, and copySha256 that of the bytes of the copy. binarySha256 is the hash of the analyzed program file. "
        + "program.txt and libraries/*.txt were written from the results of the analysis, so their originalSha256 is that of the program file or library. changedLines are the lines, counted from 1, that differ from the original.";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private sealed record Index(string About, IReadOnlyList<EvidenceFile> Files);

    /// <summary>
    /// Makes all copies again and replaces the earlier ones in one step. Call it under <see cref="SpecStore.LockAsync"/>:
    /// two runs would use the same folders.
    /// </summary>
    /// <exception cref="InvalidDataException">The stored results do not fit the files of the project; the earlier copies were kept.</exception>
    /// <exception cref="IOException">A file could not be read or written; the message names it, and the earlier copies were kept.</exception>
    public static async Task<IReadOnlyList<EvidenceFile>> WriteAsync(string projectDirectory, NativeKnowledge knowledge, TrafficRedactor redactor, CancellationToken ct = default)
    {
        await RecoverAsync(projectDirectory, null, ct).ConfigureAwait(false);
        using var draft = await PrepareAsync(projectDirectory, knowledge, redactor, ct).ConfigureAwait(false);
        await draft.ReplaceAsync(() => Task.CompletedTask, ct).ConfigureAwait(false);
        return draft.Files;
    }

    /// <summary>
    /// Puts back the copies that belong to the specification, when a run was ended while it replaced them. Call it before
    /// anything is read from them.
    /// </summary>
    /// <param name="projectDirectory">The folder of the project.</param>
    /// <param name="indexSha256"><see cref="AppSpec.EvidenceSha256"/>; null when it is not known.</param>
    /// <param name="ct">Cancels it before it changes something.</param>
    internal static async Task RecoverAsync(string projectDirectory, string? indexSha256, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetFullPath(new SpecStore(projectDirectory).Folder), FolderName);
        var made = folder + ".new";
        var replaced = folder + ".old";
        try
        {
            if (!Directory.Exists(replaced))
                return;
            if (Directory.Exists(folder))
            {
                if (await IsIndexAsync(folder, indexSha256, ct).ConfigureAwait(false))
                    return;
                // A run saves the hash after the moves. So when it fits neither folder, the saved file was changed after a finished
                // run, and the copies in place are the later ones. Only a file that never had a hash can be older than them; the
                // next finished run makes both fit, and without a hash no fact is judged by these copies.
                if (!await IsIndexAsync(replaced, indexSha256, ct).ConfigureAwait(false)
                    && (await IsCompleteAsync(folder, ct).ConfigureAwait(false) || !await IsCompleteAsync(replaced, ct).ConfigureAwait(false)))
                    return;
                Delete(made);
                await MoveAsync(folder, made, ct).ConfigureAwait(false);
            }
            await MoveAsync(replaced, folder, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw NotCopied(ex);
        }
    }

    private static async Task<bool> IsIndexAsync(string folder, string? sha256, CancellationToken ct)
    {
        var path = Path.Combine(folder, IndexFile);
        return sha256 is not null && File.Exists(path) && HashOf(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> IsCompleteAsync(string folder, CancellationToken ct)
    {
        try
        {
            return await ReadIndexOfAsync(folder, ct).ConfigureAwait(false) is { Count: > 0 } files && files.All(f => File.Exists(Path.Combine(folder, f.File)));
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// The text of these copies as they are now, before the next ones replace them. Left out is what is not there or was
    /// changed since the run that made it: the facts were not taken from that text.
    /// </summary>
    /// <param name="specFolder">The folder <c>spec</c> of the project.</param>
    /// <param name="indexSha256"><see cref="AppSpec.EvidenceSha256"/>; null when it is not known.</param>
    /// <param name="isWanted">Which of them are read.</param>
    /// <param name="ct">Cancels the reading.</param>
    /// <returns>The whole index, which is empty when it is not the one of the specification, and the texts by their paths.</returns>
    internal static async Task<(IReadOnlyList<EvidenceFile> Index, IReadOnlyDictionary<string, string> Texts)> ReadCurrentAsync(string specFolder, string? indexSha256, Func<EvidenceFile, bool> isWanted, CancellationToken ct)
    {
        var folder = Path.GetFullPath(Path.Combine(specFolder, FolderName));
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (!await IsIndexAsync(folder, indexSha256, ct).ConfigureAwait(false))
                return ([], texts);
            var index = await ReadIndexOfAsync(folder, ct).ConfigureAwait(false);
            foreach (var file in index.Where(isWanted))
            {
                var path = Path.Combine(folder, file.File);
                if (File.Exists(path) && await ReadBytesAsync(path, ct).ConfigureAwait(false) is var bytes && HashOf(bytes) == file.CopySha256)
                    texts[file.File] = Encoding.UTF8.GetString(bytes);
            }
            return (index, texts);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw NotCopied(ex);
        }
    }

    private static async Task<byte[]> ReadBytesAsync(string path, CancellationToken ct)
    {
        try
        {
            var stream = await FileInUse.OpenReadAsync(path, ct).ConfigureAwait(false);
            await using var closing = stream.ConfigureAwait(false);
            using var content = new MemoryStream();
            await stream.CopyToAsync(content, ct).ConfigureAwait(false);
            return content.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw NotCopied(ex);
        }
    }

    /// <summary>Makes the copies next to the earlier ones, which stay in use until <see cref="EvidenceDraft.ReplaceAsync"/>. Call <see cref="RecoverAsync"/> first. The errors and the lock are those of <see cref="WriteAsync"/>.</summary>
    internal static async Task<EvidenceDraft> PrepareAsync(string projectDirectory, NativeKnowledge knowledge, TrafficRedactor redactor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(projectDirectory);
        ArgumentNullException.ThrowIfNull(knowledge);
        ArgumentNullException.ThrowIfNull(redactor);

        var folder = Path.Combine(Path.GetFullPath(new SpecStore(projectDirectory).Folder), FolderName);
        var made = folder + ".new";
        var replaced = folder + ".old";
        var isMade = false;
        try
        {
            Delete(made);
            Directory.CreateDirectory(made);

            var run = new Run(Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory)), made, knowledge, redactor);
            var files = await run.CopyAsync(ct).ConfigureAwait(false);
            var entryType = await run.EntryTypeAsync(ct).ConfigureAwait(false);
            var index = JsonSerializer.SerializeToUtf8Bytes(new Index(About, files), NativeBinaryAnalyzer.JsonOptions);
            await AtomicFile.WriteAllBytesAsync(Path.Combine(made, IndexFile), index, ct).ConfigureAwait(false);
            isMade = true;
            return new EvidenceDraft(folder, made, replaced, files, HashOf(index), entryType);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw NotCopied(ex);
        }
        finally
        {
            if (!isMade)
                TryDelete(made);
        }
    }

    private static IOException NotCopied(Exception ex)
    {
        var message = $"The evidence was not copied: {ex.Message} {Kept}";
        return FileInUse.Is(ex) ? FileInUse.Error(message, ex) : new IOException(message, ex);
    }

    /// <summary>New copies that are not in use yet. Disposing it deletes them, unless they replaced the earlier ones.</summary>
    internal sealed class EvidenceDraft(string folder, string made, string replaced, IReadOnlyList<EvidenceFile> files, string indexSha256, string? entryType) : IDisposable
    {
        public IReadOnlyList<EvidenceFile> Files => files;

        /// <summary>To be saved as <see cref="AppSpec.EvidenceSha256"/>.</summary>
        public string IndexSha256 => indexSha256;

        /// <summary>The type with which the program starts, by its name in the metadata; null when it is not known.</summary>
        public string? EntryType => entryType;

        public async Task<string> ReadAsync(EvidenceFile file, CancellationToken ct) => Encoding.UTF8.GetString(await ReadBytesAsync(Path.Combine(made, file.File), ct).ConfigureAwait(false));

        /// <summary>
        /// Puts the new copies in the place of the earlier ones and then saves what was read from them. When either fails, the
        /// earlier copies come back. This also counts for a <paramref name="save"/> that is cancelled, so it may only be cancelled
        /// while the earlier file is still in place.
        /// </summary>
        public async Task ReplaceAsync(Func<Task> save, CancellationToken ct)
        {
            var hasEarlier = Directory.Exists(folder);
            var setAside = folder + ".older";
            var hasSetAside = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                // RecoverAsync did not need it, but nothing that was there at the start is deleted before the save.
                if (Directory.Exists(replaced))
                {
                    Delete(setAside);
                    await MoveAsync(replaced, setAside, ct).ConfigureAwait(false);
                    hasSetAside = true;
                }
                if (hasEarlier)
                    await MoveAsync(folder, replaced, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (hasSetAside)
                    TryMove(setAside, replaced);
                if (ex is IOException or UnauthorizedAccessException)
                    throw NotCopied(ex);
                throw;
            }
            var isInPlace = false;
            try
            {
                await MoveAsync(made, folder, CancellationToken.None).ConfigureAwait(false);
                isInPlace = true;
                await save().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await PutBackAsync(isInPlace, hasEarlier, ex).ConfigureAwait(false);
                if (hasSetAside)
                    TryMove(setAside, replaced);
                if (!isInPlace && ex is IOException or UnauthorizedAccessException)
                    throw NotCopied(ex);
                throw;
            }
            TryDelete(replaced);
            TryDelete(setAside);
        }

        /// <summary>When it fails, the folder keeps the other name until the next successful run deletes it.</summary>
        private static void TryMove(string from, string to)
        {
            try
            {
                Directory.Move(from, to);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nothing reads it.
            }
        }

        private async Task PutBackAsync(bool isInPlace, bool hasEarlier, Exception reason)
        {
            try
            {
                if (isInPlace)
                    await MoveAsync(folder, made, CancellationToken.None).ConfigureAwait(false);
                if (hasEarlier)
                    await MoveAsync(replaced, folder, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"{reason.Message} The earlier copies in spec/evidence could not be put back either: {ex.Message} spec/spec.json was kept, but does not fit the copies. Run `prybar spec facts` again.", reason);
            }
        }

        public void Dispose() => TryDelete(made);
    }

    /// <summary>Returns an empty list when there are no copies.</summary>
    /// <param name="specFolder">The folder <c>spec</c> of the project.</param>
    /// <param name="ct">Cancels the reading.</param>
    /// <exception cref="InvalidDataException">The index is damaged; the message names it.</exception>
    public static async Task<IReadOnlyList<EvidenceFile>> ReadIndexAsync(string specFolder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(specFolder);
        return await ReadIndexOfAsync(Path.GetFullPath(Path.Combine(specFolder, FolderName)), ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<EvidenceFile>> ReadIndexOfAsync(string folder, CancellationToken ct)
    {
        var path = Path.Combine(folder, IndexFile);
        if (!File.Exists(path))
            return [];
        var index = await JsonFile.ReadAsync<Index>(path, NativeBinaryAnalyzer.JsonOptions, ct).ConfigureAwait(false);
        // An agent can edit the file, and what reads the copies trusts these paths.
        if (index?.Files is not { } files || files.Any(f => f is not { File.Length: > 0, Assembly: not null, OriginalSha256: not null, CopySha256: not null, BinarySha256: not null, ChangedLines: not null }
            || Path.IsPathRooted(f.File) || !AppInventoryScanner.IsInside(folder, Path.GetFullPath(Path.Combine(folder, f.File)))))
        {
            throw new InvalidDataException($"{path} is damaged: an entry is not complete or names a file outside this folder. Run `prybar spec facts` again.");
        }
        return files;
    }

    private sealed class Run(string project, string target, NativeKnowledge knowledge, TrafficRedactor redactor)
    {
        private readonly List<EvidenceFile> _files = [];
        private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);

        public async Task<IReadOnlyList<EvidenceFile>> CopyAsync(CancellationToken ct)
        {
            var program = FindProgram();
            await AddFactsAsync(ProgramFile, program, program.Assemblies.Count > 0 ? program.Assemblies[0] : null, AssemblyOf(program), isFile: true, ct).ConfigureAwait(false);
            await AddLibrariesAsync(program, ct).ConfigureAwait(false);
            await AddSettingsAsync(program, ct).ConfigureAwait(false);
            var done = new HashSet<string>(StringComparer.Ordinal);
            foreach (var binary in knowledge.Binaries.Where(b => b.SourceFolder is not null && !knowledge.IsOutsideApp(b)))
            {
                if (done.Add(binary.SourceFolder!)) // The same file under two names.
                    await AddSourceAsync(binary, ct).ConfigureAwait(false);
            }
            return _files;
        }

        private NativeBinaryInfo FindProgram()
        {
            var app = knowledge.Inventory;
            var copy = app?.Files.FirstOrDefault(f => app.Program is null ? f.IsMain : f.Path.Equals(app.Program, AppInventoryScanner.PathComparison))?.AnalyzedAs;
            return knowledge.Binaries.FirstOrDefault(b => b.Path.Equals(copy, StringComparison.OrdinalIgnoreCase))
                ?? (app?.Program is null ? knowledge.Binaries.FirstOrDefault(b => !knowledge.IsOutsideApp(b)) : null)
                ?? throw new InvalidDataException($"The project has no results for {TerminalText.Escape(app?.Program) switch { "" => "a program", var name => name }}. {AnalyzeAgain} {Kept}");
        }

        // ── Source ───────────────────────────────────────────────────────────

        private async Task AddSourceAsync(NativeBinaryInfo binary, CancellationToken ct)
        {
            var folder = InProject(binary.SourceFolder!, DotNetAnalyzer.SourceFolder);
            if (!Directory.Exists(folder))
                throw new InvalidDataException($"The C# source of {NameOf(binary)} is not in the project any more. {AnalyzeAgain} {Kept}");
            var sources = new List<FileInfo>();
            Collect(new DirectoryInfo(folder), sources);
            if (sources.Count < binary.SourceFileCount)
                throw new InvalidDataException($"The C# source of {NameOf(binary)} is not complete: it had {binary.SourceFileCount} files and {sources.Count} are left. Run `prybar native analyze --program` again with --no-cache. {Kept}");

            // A program that is packed into one file has a folder for each assembly in it.
            var isPacked = binary.SourceFolder!.TrimEnd('/').Split('/') is { Length: 5 };
            var folders = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var source in sources.OrderBy(f => f.FullName, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var parts = Path.GetRelativePath(folder, source.FullName).Split(Path.DirectorySeparatorChar);
                var assembly = isPacked && parts.Length > 1 ? parts[0] : AssemblyOf(binary);
                if (!folders.TryGetValue(assembly, out var assemblyFolder))
                    folders[assembly] = assemblyFolder = Unused(SourceCopies + (SafeName(assembly).TrimEnd('.', ' ') is { Length: > 0 } name ? name : "_")); // Windows drops them at the end.
                var inside = parts.Skip(isPacked && parts.Length > 1 ? 1 : 0).Select(SafeName);
                await AddAsync(Unused($"{assemblyFolder}/{string.Join('/', inside)}"), Name(assembly), await ReadAsync(source.FullName, ct).ConfigureAwait(false), binary, "source", ct).ConfigureAwait(false);
            }
        }

        /// <summary>Links are left out: Prybar makes none here, and they can lead to any file.</summary>
        private static void Collect(DirectoryInfo folder, List<FileInfo> files)
        {
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                if (IsLink(entry))
                    continue;
                if (entry is DirectoryInfo inner)
                    Collect(inner, files);
                else if (entry is FileInfo file && file.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase))
                    files.Add(file);
            }
        }

        // ── Settings ─────────────────────────────────────────────────────────

        private async Task AddSettingsAsync(NativeBinaryInfo program, CancellationToken ct)
        {
            if (knowledge.Inventory?.SettingsCopy is not { } copy)
                return;
            var path = InProject(copy, SettingsFolder);
            if (!File.Exists(path))
                throw new InvalidDataException($"The copy of the settings file is not in the project any more. {AnalyzeAgain} {Kept}");
            var content = await ReadAsync(path, ct).ConfigureAwait(false);
            if (knowledge.Inventory.SettingsSha256 is { } sha && !sha.Equals(HashOf(content), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The copy of the settings file was changed after the analysis. {AnalyzeAgain} {Kept}");
            await AddAsync(SettingsCopies + SafeName(HashPrefix().Replace(Path.GetFileName(path), string.Empty)), Name(AssemblyOf(program)), content, program, "settings", ct).ConfigureAwait(false);
        }

        // ── Metadata ─────────────────────────────────────────────────────────

        /// <summary>The same facts for the libraries of the program, also for those that are packed into one of its files.</summary>
        private async Task AddLibrariesAsync(NativeBinaryInfo program, CancellationToken ct)
        {
            foreach (var binary in knowledge.Binaries.Where(b => b.Path == program.Path || !knowledge.IsOutsideApp(b)))
            {
                if (binary.Path != program.Path)
                    await AddAsync(AssemblyOf(binary), binary.Assemblies.Count > 0 ? binary.Assemblies[0] : null, isFile: true).ConfigureAwait(false);
                foreach (var packed in binary.Assemblies.Skip(1))
                    await AddAsync(packed.Name, packed, isFile: false).ConfigureAwait(false);

                Task AddAsync(string name, DotNetAssembly? assembly, bool isFile) =>
                    AddFactsAsync(Unused($"{LibrariesCopies}{FileNameOf(name)}.txt"), binary, assembly, name, isFile, ct);
            }
        }

        /// <summary>A name from the metadata of an assembly can hold anything.</summary>
        private string FileNameOf(string name)
        {
            var safe = NoFileName().Replace(SafeName(name), "_");
            return safe[..Math.Min(safe.Length, 100)];
        }

        /// <summary>What one assembly states, one fact in each line.</summary>
        /// <param name="file">The path of the copy.</param>
        /// <param name="binary">The file that the assembly is in.</param>
        /// <param name="assembly">The assembly; null for a native program.</param>
        /// <param name="name">Its name.</param>
        /// <param name="isFile">Whether what is known about the file belongs to this assembly.</param>
        /// <param name="ct">Cancels the writing.</param>
        private async Task AddFactsAsync(string file, NativeBinaryInfo binary, DotNetAssembly? assembly, string name, bool isFile, CancellationToken ct)
        {
            var lines = new List<(string Original, string Copy)>();
            var known = new HashSet<(string, string)>();
            void Add(string label, string kind, string? value)
            {
                if (string.IsNullOrWhiteSpace(value))
                    return;
                var line = ($"{label}: {OneLine(value)}", $"{label}: {OneLine(Hide(file, () => redactor.RedactFound(kind, value)))}");
                if (known.Add(line))
                    lines.Add(line);
            }

            Add("target framework", "name", assembly?.TargetFramework);
            Add("runtime version", "name", assembly?.RuntimeVersion);
            foreach (var reference in assembly?.References ?? [])
                Add("reference", "name", $"{reference.Name} {reference.Version}".TrimEnd());
            foreach (var import in isFile ? binary.Imports : [])
                Add("native call", "name", import.Library is null ? import.Name : $"{import.Library}!{import.Name}");
            foreach (var url in isFile ? binary.Urls : [])
                Add("address", "url", url.Url);
            Add("assembly version", "name", assembly?.Version);
            if (isFile)
                Add("file version", "name", await FileVersionAsync(binary, ct).ConfigureAwait(false));
            // Last, so that the other lines keep their numbers.
            if (file == ProgramFile && await ReadAnalyzedAsync(binary, ct).ConfigureAwait(false) is var (_, content))
                AddBuild(ProgramBuild.Read(content));

            void AddBuild(ProgramBuild build)
            {
                Add(MetadataFacts.PdbFile, "name", build.PdbPath);
                Add(MetadataFacts.Processor, "name", build.Processor);
                Add(MetadataFacts.Build, "name", build.IsOptimized is not { } isOptimized ? null : isOptimized ? MetadataFacts.Optimized : MetadataFacts.NotOptimized);
                Add(MetadataFacts.Product, "string", build.Product);
                Add(MetadataFacts.Company, "string", build.Company);
                Add(MetadataFacts.Copyright, "string", build.Copyright);
                Add(MetadataFacts.Description, "string", build.Description);
                foreach (var problem in build.Problems)
                    Add(MetadataFacts.NotRead, "name", problem);
            }

            await StoreAsync(file, Name(name), binary.Sha256, binary, [.. lines.Select(l => l.Original), ""], [.. lines.Select(l => l.Copy), ""], ct).ConfigureAwait(false);
        }

        /// <summary>From the version resource of the copy in the project; null when that is not the analyzed file.</summary>
        private async Task<string?> FileVersionAsync(NativeBinaryInfo program, CancellationToken ct) =>
            // This reads the file as data and does not load it.
            await ReadAnalyzedAsync(program, ct).ConfigureAwait(false) is var (path, _) ? FileVersionInfo.GetVersionInfo(path).FileVersion?.Trim() : null;

        /// <summary>The type with which the program starts; null when its copy does not say, or is not the analyzed file.</summary>
        public async Task<string?> EntryTypeAsync(CancellationToken ct) =>
            await ReadAnalyzedAsync(FindProgram(), ct).ConfigureAwait(false) is var (_, content) ? DotNetAnalyzer.EntryTypeOf(content) : null;

        /// <summary>The copy of a program file in the project; null when it is not there or is not the analyzed file.</summary>
        private async Task<(string Path, byte[] Content)?> ReadAnalyzedAsync(NativeBinaryInfo binary, CancellationToken ct)
        {
            var path = Path.GetFullPath(Path.Combine(project, binary.Path));
            if (!AppInventoryScanner.IsInside(project, path) || HasLink(path) || !File.Exists(path))
                return null;
            var content = await ReadAsync(path, ct).ConfigureAwait(false);
            return binary.Sha256.Equals(HashOf(content), StringComparison.OrdinalIgnoreCase) ? (path, content) : null;
        }

        // ── All files ────────────────────────────────────────────────────────

        private Task AddAsync(string file, string assembly, byte[] content, NativeBinaryInfo binary, string kind, CancellationToken ct)
        {
            var text = TextOf(content);
            var original = text.Split('\n');
            // In a text that was not decoded, no credential would be recognized.
            var copy = text.Contains('\0', StringComparison.Ordinal) ? [.. original.Select(_ => Mark)] : KeepNumbers(original, LineFeeds(Hide(file, () => redactor.RedactFound(kind, text))).Split('\n'));
            return StoreAsync(file, assembly, HashOf(content), binary, original, copy, ct);
        }

        private async Task StoreAsync(string file, string assembly, string originalSha256, NativeBinaryInfo binary, string[] original, string[] copy, CancellationToken ct)
        {
            var path = Path.GetFullPath(Path.Combine(target, file));
            if (!AppInventoryScanner.IsInside(target, path) || path == target)
                throw new InvalidDataException($"{TerminalText.Escape(file)} would be written outside spec/evidence. {Kept}");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = Encoding.UTF8.GetBytes(string.Join('\n', copy));
            await AtomicFile.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
            _files.Add(new EvidenceFile(file, assembly, originalSha256, HashOf(bytes), binary.Sha256, [.. Enumerable.Range(1, copy.Length).Where(n => original[n - 1] != copy[n - 1])]));
        }

        /// <summary>The path of something that Prybar stored. It comes from a file that can be edited or shared.</summary>
        private string InProject(string relative, string parent)
        {
            var path = Path.GetFullPath(Path.Combine(project, relative));
            var root = Path.GetFullPath(Path.Combine(project, parent));
            if (path == Path.TrimEndingDirectorySeparator(root) || !AppInventoryScanner.IsInside(root, path) || HasLink(path))
                throw new InvalidDataException($"{TerminalText.Escape(relative)} is not a place in {parent} of the project, or it is a link. {AnalyzeAgain} {Kept}");
            return path;
        }

        /// <summary>Whether the path or a folder around it, up to the project, is a link.</summary>
        private bool HasLink(string path)
        {
            for (var at = path; at is not null && at.Length > project.Length; at = Path.GetDirectoryName(at))
            {
                if (IsLink(Directory.Exists(at) ? new DirectoryInfo(at) : new FileInfo(at)))
                    return true;
            }
            return false;
        }

        private async Task<byte[]> ReadAsync(string path, CancellationToken ct)
        {
            try
            {
                var stream = await FileInUse.OpenReadAsync(path, ct).ConfigureAwait(false);
                await using var closing = stream.ConfigureAwait(false);
                using var content = new MemoryStream();
                await stream.CopyToAsync(content, ct).ConfigureAwait(false);
                return content.ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"{TerminalText.Escape(Path.GetRelativePath(project, path))} cannot be read: {ex.Message}", ex) { HResult = ex.HResult };
            }
        }

        private static string AssemblyOf(NativeBinaryInfo binary) => Path.GetFileNameWithoutExtension(binary.Path);

        private string NameOf(NativeBinaryInfo binary) => TerminalText.Escape(Path.GetFileName(knowledge.DisplayName(binary)));

        private string Name(string name) => TerminalText.Escape(redactor.RedactFound("name", name));

        /// <summary>A name of a file or folder that exists, in which a secret was hidden.</summary>
        private string SafeName(string name) => redactor.RedactFound("name", name);

        /// <summary>Two programs can have the same name, and two names can become the same when a secret is hidden.</summary>
        private string Unused(string path)
        {
            var name = path;
            for (var n = 2; !_used.Add(name); n++)
                name = Path.GetExtension(path) is (".cs" or ".txt") and var type ? $"{path[..^type.Length]}-{n}{type}" : $"{path}-{n}";
            return name;
        }
    }

    /// <summary>Names the file when its credentials cannot be hidden. Without that, it is not copied.</summary>
    internal static string Hide(string file, Func<string> hide)
    {
        try
        {
            return hide();
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            throw new InvalidDataException($"The credentials in {TerminalText.Escape(file)} could not be hidden, so nothing was copied: {ex.Message} {Kept}", ex);
        }
    }

    /// <summary>
    /// The copy with as many lines as the original. The redactor keeps them where it can. Otherwise everything between the
    /// first and the last change is hidden, because nothing says which line became which.
    /// </summary>
    internal static string[] KeepNumbers(string[] original, string[] copy)
    {
        if (copy.Length == original.Length)
            return copy;
        var shorter = Math.Min(original.Length, copy.Length);
        var start = 0;
        while (start < shorter && original[start] == copy[start])
            start++;
        var end = 0;
        while (end < shorter - start && original[^(end + 1)] == copy[^(end + 1)])
            end++;
        return [.. original[..start], .. Enumerable.Repeat(Mark, original.Length - start - end), .. original[^end..]];
    }

    /// <summary>The text without a byte order mark and with LF as the line end.</summary>
    private static string TextOf(byte[] content)
    {
        string text;
        // XML and JSON begin with an ASCII character, so a zero next to it shows UTF-16 also without a byte order mark.
        if (content is [not 0, 0, ..] or [0, not 0, ..])
            return LineFeeds((content[0] == 0 ? Encoding.BigEndianUnicode : Encoding.Unicode).GetString(content));
        try
        {
            using var reader = new StreamReader(new MemoryStream(content), StrictUtf8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            // Old settings files are often in the encoding of their computer. No character is lost this way.
            text = Encoding.Latin1.GetString(content);
        }
        return LineFeeds(text.TrimStart('\uFEFF'));
    }

    private static string LineFeeds(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>For a file with one fact in each line. A name cannot begin a second one.</summary>
    private static string OneLine(string value) => TerminalText.Escape(value.Trim());

    private static string HashOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>Other reparse points, such as files in a cloud folder, are read as normal files.</summary>
    private static bool IsLink(FileSystemInfo entry) => entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is not null;

    /// <summary>What <c>native analyze</c> puts before the name of a settings file.</summary>
    [GeneratedRegex("^[0-9a-f]{16}-(?=.)", RegexOptions.CultureInvariant)]
    private static partial Regex HashPrefix();

    [GeneratedRegex("""[\x00-\x1f<>:"/\\|?*]|[. ]+$""", RegexOptions.CultureInvariant)]
    private static partial Regex NoFileName();

    // ── Folders ──────────────────────────────────────────────────────────────

    /// <summary>Windows refuses to move a folder while another program reads a file in it, which is over in a moment.</summary>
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

    private static void Delete(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use; the next run deletes it.
        }
    }
}
