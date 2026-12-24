using System.Diagnostics;
using System.Text.RegularExpressions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;

namespace Prybar.Native;

/// <summary>
/// Lists the files of an application folder and picks the ones to analyze. Links are never followed: a target
/// inside the folder is met on its own path, and one outside does not belong to the application.
/// </summary>
public static partial class AppInventoryScanner
{
    public const int DefaultMaxFiles = 25;

    /// <summary>Files are read into memory for the static analysis, so a larger one is only listed.</summary>
    public const long MaxFileBytes = 512L * 1024 * 1024;

    /// <summary>An archive is read in parts, and only its scripts.</summary>
    public const long MaxArchiveBytes = 2048L * 1024 * 1024;

    /// <summary>Start of the reason of files that are over these limits.</summary>
    public const string TooLarge = "larger than ";

    /// <summary>At most this many files are listed one by one; the counts always cover all of them.</summary>
    public const int MaxListedFiles = 2000;

    public const string MainSelection =
        "Main programs are the program files (not libraries) in the folder nearest the top that has any. " +
        "If there are none, start scripts count, and then Java archives that can be started. " +
        "The programs of a Java runtime that comes with the application do not count. " +
        "Names that look like an installer, updater, helper or crash reporter, and well-known tools such as ffmpeg, are left out when there are others. " +
        "This is a guess from the file layout, not something the application states.";

    private static readonly string[] SupportingNames = ["unins", "setup", "install", "updat", "crash", "helper"];

    // Runtime files that ship with many applications say little about this one, so they are analyzed last.
    private static readonly string[] RuntimeNames =
        ["api-ms-win-", "ext-ms-", "vcruntime", "msvcp", "msvcr", "ucrtbase", "concrt", "mfc1", "d3dcompiler", "libgcc", "libstdc++", "libwinpthread"];

    /// <summary>Lists every file, in the order in which they should be analyzed and shown.</summary>
    /// <param name="folder">The application folder. The folder itself may be a link.</param>
    /// <param name="excludeDirectory">A directory below <paramref name="folder"/> to skip (Prybar's own project data).</param>
    /// <param name="ct">Cancels the scan.</param>
    public static IReadOnlyList<AppFile> Scan(string folder, string? excludeDirectory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var exclude = excludeDirectory is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(excludeDirectory));
        var files = new List<AppFile>();
        var pending = new Stack<(string Directory, string Prefix)>([(root, string.Empty)]);
        while (pending.TryPop(out var next))
        {
            ct.ThrowIfCancellationRequested();
            var (directory, prefix) = next;
            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).ToList();
            }
            catch (Exception ex) when (directory != root && ex is (IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException))
            {
                files.Add(Unreadable(prefix.TrimEnd('/'), FolderNotReadable));
                continue;
            }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                // The full name is not used for this, because the system changes some names in it, such as "nul" and "a.".
                var path = prefix + entry.Name;
                if (WhyNotOpened(root, entry) is { } reason)
                    files.Add(Unreadable(path, reason));
                else if (entry is FileInfo file)
                    files.Add(Describe(path, file));
                else if (entry.FullName.Equals(exclude, PathComparison) || entry.Name is StoredNames.ProjectsFolder or StoredNames.FormerProjectsFolder)
                    files.Add(Unreadable(path, "Prybar project data, skipped"));
                else
                    pending.Push((entry.FullName, path + '/'));
            }
        }
        if (FindUnpackedElectronApp(files) is { } app && files.FindIndex(f => f.Path == app + PackageFile && f.Kind != AppFileKind.Unreadable) is var at and >= 0)
            files[at] = files[at] with { Kind = AppFileKind.ElectronFolder, Role = "unpacked Electron application", NotAnalyzedReason = null };
        return Order(files);
    }

    /// <summary>Describes some files of one folder, in the order of their names in the list.</summary>
    public static IReadOnlyList<AppFile> Describe(string folder, IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var root = Path.GetFullPath(folder);
        return names.Select(name =>
        {
            var file = new FileInfo(Path.Combine(root, name));
            return WhyNotOpened(root, file) is { } reason ? Unreadable(name, reason) : Describe(name, file);
        }).ToList();
    }

    private static string? WhyNotOpened(string root, FileSystemInfo entry) =>
        IsDeviceName(entry.Name) ? "has the name of a Windows device, not opened"
        : OperatingSystem.IsWindows() && (entry.Name[^1] is '.' or ' ') ? "its name ends with a dot or space, so Windows would open another file; not opened"
        : IsLink(entry) ? DescribeLink(root, entry) : null;

    /// <summary>Start of the reason of files that <c>--max-files</c> left out.</summary>
    public const string OverLimit = "over the limit of ";

    private const string PackageFile = "/package.json";

    /// <summary>True for the kinds that <c>prybar native analyze</c> reads itself in an application.</summary>
    public static bool CanBeAnalyzed(AppFileKind kind) =>
        kind is AppFileKind.Native or AppFileKind.DotNet or AppFileKind.ElectronArchive or AppFileKind.ElectronFolder;

    /// <summary>
    /// Picks the first <paramref name="maxFiles"/> files of each kind and gives each a file name of its own, because two
    /// folders can hold files with the same name. Assemblies of .NET itself come last. All others that could be analyzed
    /// get the reason they are left out.
    /// </summary>
    public static (IReadOnlyList<AppFile> Files, IReadOnlyList<(AppFile File, string CopyName)> Selected) Select(IReadOnlyList<AppFile> files, int maxFiles, IReadOnlyDictionary<string, string>? earlierNames = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        var selected = new List<(AppFile, string)>();
        // A file keeps the name of its copy, so its earlier results are found and no other file takes the name.
        var names = earlierNames ?? new Dictionary<string, string>();
        var taken = files.Select(f => names.GetValueOrDefault(f.Path)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chosen = files.Where(IsOpen).GroupBy(f => f.Kind)
            .SelectMany(g => g.OrderBy(f => f.Kind == AppFileKind.DotNet && !f.IsMain && DotNet.DotNetAnalyzer.IsFrameworkName(f.Path) ? 1 : 0).Take(maxFiles))
            .Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var result = files.Select(file =>
        {
            if (!IsOpen(file))
                return file;
            if (!chosen.Contains(file.Path))
                return file with { NotAnalyzedReason = $"{OverLimit}{maxFiles} files (raise --max-files)" };
            // The folder is packed into one file; its package.json is only one part of it.
            var source = file.Kind == AppFileKind.ElectronFolder ? file.Path[..^PackageFile.Length] + ".packed.asar" : file.Path;
            selected.Add((file, names.TryGetValue(file.Path, out var name) ? name : UniqueName(source, taken)));
            return file;
        }).ToList();
        return (result, selected);

        static bool IsOpen(AppFile file) => CanBeAnalyzed(file.Kind) && file.NotAnalyzedReason is null;
    }

    public static AppInventory Build(string folder, int maxFiles, IReadOnlyList<AppFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        return new AppInventory
        {
            Folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
            MaxFiles = maxFiles,
            MainSelection = MainSelection,
            TotalFiles = files.Count,
            KindCounts = files.GroupBy(f => f.Kind).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count()),
            NotAnalyzed = files.Where(f => f.AnalyzedAs is null)
                .GroupBy(f => f.NotAnalyzedReason ?? "unknown", StringComparer.Ordinal)
                .OrderByDescending(g => g.Count())
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            UnpackedElectronApp = FindUnpackedElectronApp(files),
            Files = files.Take(MaxListedFiles).ToList(),
            FilesNotListed = Math.Max(0, files.Count - MaxListedFiles),
        };
    }

    /// <summary>True for a file that is there but could not be opened, which can be different a moment later.</summary>
    public static bool IsUnreadableNow(AppFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.Kind == AppFileKind.Unreadable && (file.NotAnalyzedReason == AccessDenied || file.NotAnalyzedReason?.StartsWith(NotReadable, StringComparison.Ordinal) == true);
    }

    /// <summary>Reason of a folder that could not be listed. Nothing is known about the files in it.</summary>
    public const string FolderNotReadable = "folder could not be read";

    private const string AccessDenied = "access denied";
    private const string NotReadable = "could not be read";

    public static bool IsProgram(AppFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.Role?.EndsWith("program", StringComparison.Ordinal) == true;
    }

    /// <summary>
    /// On Windows and Linux, Electron runs <c>resources/app</c> when there is no archive, and ships
    /// <c>chrome_100_percent.pak</c> next to <c>resources</c>. Both together are a reliable sign. On macOS this is not detected.
    /// </summary>
    private static string? FindUnpackedElectronApp(IReadOnlyList<AppFile> files)
    {
        const string Package = "resources/app" + PackageFile;
        var paths = files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return paths.Where(p => p.EndsWith(Package, StringComparison.OrdinalIgnoreCase))
            .Where(p => paths.Contains(p[..^Package.Length] + "chrome_100_percent.pak"))
            .Select(p => p[..p.LastIndexOf('/')])
            .FirstOrDefault();
    }

    /// <summary>Opening such a name can reach a device instead of the file, and wait for it forever.</summary>
    internal static bool IsDeviceName(string name)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        var stem = name.AsSpan(0, name.IndexOf('.', StringComparison.Ordinal) is var dot and >= 0 ? dot : name.Length).TrimEnd();
        return DeviceNames.Contains(stem.ToString(), StringComparer.OrdinalIgnoreCase)
            || (stem.Length == 4 && char.IsAsciiDigit(stem[3]) && (stem.StartsWith("com", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("lpt", StringComparison.OrdinalIgnoreCase)));
    }

    private static readonly string[] DeviceNames = ["con", "prn", "aux", "nul", "conin$", "conout$"];

    /// <summary>Whether a path is the folder itself or lies inside it. Also right for a drive root, which ends with a separator.</summary>
    public static bool IsInside(string folder, string path)
    {
        var relative = Path.GetRelativePath(folder, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    public static StringComparison PathComparison => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static AppFile Unreadable(string path, string reason) =>
        new() { Path = path, Kind = AppFileKind.Unreadable, NotAnalyzedReason = reason };

    /// <summary>Other reparse points, such as cloud files, have no link target and are read as normal files.</summary>
    private static bool IsLink(FileSystemInfo entry) =>
        entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is not null;

    private static string DescribeLink(string root, FileSystemInfo entry)
    {
        try
        {
            var target = entry.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            return target is not null && IsInside(root, target)
                ? "link to another place in this folder"
                : "link that leads outside the folder, not followed";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "link that cannot be resolved, not followed";
        }
    }

    private static AppFile Describe(string path, FileInfo info)
    {
        try
        {
            var size = info.Length;
            // Also keeps pipes and sockets, which have no length, from being opened.
            if (size == 0)
                return new AppFile { Path = path, Kind = AppFileKind.Other, NotAnalyzedReason = AppFileClassifier.EmptyReason };

            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            if (!stream.CanSeek)
                return Unreadable(path, "not a regular file");
            var found = AppFileClassifier.Classify(stream, info.Name);
            var isBundle = found.Kind == AppFileKind.Native && size <= MaxFileBytes && found.Role?.EndsWith("program", StringComparison.Ordinal) == true
                && AppFileClassifier.IsDotNetBundle(stream);
            // The machine type of a .NET file does not say where it runs, so it is not shown.
            var machine = found.Kind == AppFileKind.Native ? found.Detection : null;
            var maxBytes = found.Kind == AppFileKind.ElectronArchive ? MaxArchiveBytes : MaxFileBytes;
            return new AppFile
            {
                Path = path,
                Kind = found.Kind,
                SizeBytes = size,
                Format = found.Detection?.Format,
                Architecture = machine?.Architecture,
                Bitness = machine?.Bitness,
                Role = found.Role,
                IsDotNetBundle = isBundle,
                StatedAs = found.Detection?.Format == BinaryFormat.Pe ? ReadVersionInformation(info.FullName) : null,
                NotAnalyzedReason = found.Reason ?? (size > maxBytes ? $"{TooLarge}{maxBytes / (1024 * 1024)} MB" : null),
            };
        }
        catch (UnauthorizedAccessException)
        {
            return Unreadable(path, AccessDenied);
        }
        catch (IOException)
        {
            return Unreadable(path, NotReadable + " (in use, or a disk error)");
        }
#pragma warning disable CA1031 // One odd file must not end the scan of all the others.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return Unreadable(path, $"{NotReadable} ({ex.GetType().Name})");
        }
    }

    /// <summary>Reads the version resource; the file is not loaded as code. Outside Windows only .NET files give a result.</summary>
    private static string? ReadVersionInformation(string path)
    {
        var version = FileVersionInfo.GetVersionInfo(path);
        var parts = new[] { version.FileDescription, $"{version.ProductName} {version.ProductVersion}", version.CompanyName }
            .Select(p => p?.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal);
        var text = string.Join(", ", parts);
        return text.Length switch { 0 => null, > 300 => text[..300], _ => text };
    }

    private static List<AppFile> Order(List<AppFile> files)
    {
        var paths = files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The runtime starts a .dll only with this file next to it. Without one it is a library, whatever its header says.
        bool HasRuntimeConfig(AppFile f) => paths.Contains(Path.ChangeExtension(f.Path, ".runtimeconfig.json"));
        bool IsLibraryInUse(AppFile f) => f.Kind == AppFileKind.DotNet && f.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !HasRuntimeConfig(f);

        List<AppFile> Startable(IReadOnlyList<AppFile> from)
        {
            var programs = from.Where(f => f.Kind is AppFileKind.Native or AppFileKind.DotNet && IsProgram(f)).ToList();
            if (programs.Any(f => !IsLibraryInUse(f)))
                programs.RemoveAll(IsLibraryInUse);
            if (programs.Count == 0)
                programs = from.Where(f => f.Kind == AppFileKind.Script).ToList();
            return programs.Count > 0 ? programs : from.Where(f => f.Role == AppFileClassifier.JavaProgramRole).ToList();
        }

        var javaRuntimes = files.Where(f => f.Kind == AppFileKind.Native && Path.GetFileNameWithoutExtension(f.Path).Equals("java", StringComparison.OrdinalIgnoreCase)).Select(f => RuntimeFolder(f.Path)).ToHashSet(StringComparer.Ordinal);
        var programs = Startable(files.Where(f => !javaRuntimes.Any(r => IsInJavaRuntime(f.Path, r))).ToList());
        if (programs.Count == 0)
            programs = Startable(files); // The folder is a Java runtime itself.
        if (programs.Any(f => !IsSupporting(f)))
            programs.RemoveAll(IsSupporting);
        var depth = programs.Count == 0 ? 0 : programs.Min(Depth);
        var main = programs.Where(f => Depth(f) == depth).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);

        return files
            .Select(f => main.Contains(f.Path) ? f with { IsMain = true } : f)
            .OrderBy(f => f.IsMain ? 0 : 1)
            .ThenBy(f => f.Kind switch { AppFileKind.Script or AppFileKind.Java => 1, AppFileKind.Unreadable => 2, AppFileKind.Other => 3, _ => 0 })
            .ThenBy(f => f.IsMain && !HasRuntimeConfig(f) ? 1 : 0)
            .ThenBy(f => IsProgram(f) ? 0 : 1)
            .ThenBy(f => StartsWithAny(f, RuntimeNames) ? 1 : 0)
            .ThenBy(Depth)
            .ThenByDescending(f => f.IsMain ? f.SizeBytes : 0)
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The folder of a Java runtime by the path of its <c>java</c> program, with a slash at the end: <c>jre/</c> for <c>jre/bin/java</c>.</summary>
    private static string RuntimeFolder(string java)
    {
        var folder = java[..(java.LastIndexOf('/') + 1)];
        return folder.Equals("bin/", StringComparison.OrdinalIgnoreCase) || folder.EndsWith("/bin/", StringComparison.OrdinalIgnoreCase) ? folder[..^4] : folder;
    }

    /// <summary>A runtime at the top shares its folder with the application, so only its best known programs are told apart.</summary>
    private static bool IsInJavaRuntime(string path, string runtime) => runtime.Length > 0
        ? path.StartsWith(runtime, StringComparison.Ordinal)
        : JavaPrograms.Contains(Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase);

    private static readonly string[] JavaPrograms = ["java", "javaw", "keytool"];

    private static int Depth(AppFile file) => file.Path.Count(c => c == '/');

    /// <summary>True for an installer, updater, helper or crash reporter, and for a well-known tool that applications bring along.</summary>
    public static bool IsSupporting(AppFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return SupportingNames.Any(n => Path.GetFileName(file.Path).Contains(n, StringComparison.OrdinalIgnoreCase)) || BundledTool().IsMatch(Path.GetFileName(file.Path));
    }

    [GeneratedRegex(@"^(?:ffmpeg|ffprobe|ffplay|7z|7za|7zr|7zg|unrar|curl|wget|aria2c|adb|fastboot|openssl|sqlite3|yt-dlp|youtube-dl|mkvmerge|mkvextract|mp4box|magick|gswin(?:32|64)c?|wkhtmltopdf|pdftotext|cwebp|createdump|elevate|notification_helper|chrome-sandbox)(?:[-_.]?(?:x?64|x86|x86_64|win32|win64|32|arm64))?(?:\.exe)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BundledTool();

    private static bool StartsWithAny(AppFile file, string[] prefixes) =>
        prefixes.Any(p => Path.GetFileName(file.Path).StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private static string UniqueName(string path, HashSet<string> taken)
    {
        var name = Path.GetFileName(path);
        if (taken.Add(name))
            return name;
        var withFolders = path.Replace('/', '_');
        var candidate = withFolders.Length <= 120 ? withFolders : name;
        for (var n = 2; !taken.Add(candidate); n++)
            candidate = $"{Path.GetFileNameWithoutExtension(name)}_{n}{Path.GetExtension(name)}";
        return candidate;
    }
}
