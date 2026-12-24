using Prybar.Core.Models;

namespace Prybar.Native.DotNet;

/// <summary>The files of one .NET program in a folder that can hold many. All are plain file names in that folder.</summary>
/// <param name="Program">The program. For the native starter of a .NET program, the assembly that it starts.</param>
/// <param name="Assemblies">The program first, then what it refers to, directly or through others.</param>
/// <param name="SettingsFile">Null when there is none.</param>
/// <param name="MissingReferences">Names of assemblies for which no file that fits lies next to the program. Parts of .NET are left out.</param>
public sealed record ProgramFileSet(string Program, IReadOnlyList<string> Assemblies, string? SettingsFile, IReadOnlyList<string> MissingReferences)
{
    /// <summary>What starts the program: its native starter, <c>.runtimeconfig.json</c> and <c>.deps.json</c>, as far as they are there.</summary>
    public IReadOnlyList<string> StartFiles { get; init; } = [];

    /// <summary>An <c>appsettings.json</c> next to the <see cref="SettingsFile"/>. The program can use both.</summary>
    public string? SecondSettingsFile { get; init; }
}

/// <summary>
/// The names of the files in a folder. A program for Windows can write them with other capitals than the files have, so
/// a name that no file has exactly stands for the one file that differs only in that. With two of them, nothing says
/// which one is meant.
/// </summary>
internal sealed class FileNames(IEnumerable<string> names)
{
    private readonly ILookup<string, string> _names = names.ToLookup(n => n, StringComparer.OrdinalIgnoreCase);

    public string? Find(string name)
    {
        var fitting = _names[name].ToList();
        return fitting.Contains(name, StringComparer.Ordinal) ? name : fitting is [var only] ? only : null;
    }
}

/// <summary>
/// Finds the files that belong to one .NET program by its references. Files are only read. What the program loads by a
/// name that it makes up at run time, and native libraries, are not found.
/// </summary>
public static class ProgramFiles
{
    private const string RuntimeConfig = ".runtimeconfig.json";

    /// <exception cref="InvalidDataException">The file is no .NET program.</exception>
    /// <exception cref="IOException">The program, or a file that it needs, is not there or cannot be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">As above.</exception>
    public static ProgramFileSet Of(string programPath)
    {
        var path = Path.GetFullPath(programPath);
        var folder = Path.GetDirectoryName(path) ?? throw new FileNotFoundException($"{path} is no file.");
        var files = new FileNames(new DirectoryInfo(folder).EnumerateFiles().Select(f => f.Name));

        var program = files.Find(Path.GetFileName(path)) ?? throw new FileNotFoundException($"File not found: {path}.");
        var hasRuntimeConfig = files.Find(Path.ChangeExtension(program, RuntimeConfig)) is not null;
        if (!IsDotNet(program))
        {
            // The .exe of a current .NET program is native code that starts the .dll with the same name.
            program = hasRuntimeConfig && files.Find(Path.ChangeExtension(program, ".dll")) is { } started && IsDotNet(started) ? started
                : throw new InvalidDataException($"{path} is no .NET program.");
        }

        var links = AssemblyFacts.LinksOf(InFolder(program));
        var target = links?.TargetFramework ?? (hasRuntimeConfig ? ".NETCoreApp" : ".NETFramework");
        var assemblies = new List<string> { program };
        var unresolved = new List<string>();
        // The program is loaded already, so a reference to it leads to no other file.
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { links?.Name ?? Path.GetFileNameWithoutExtension(program) };
        // Two files can mean different things with one name: 4.0 of a library is a part of .NET, and 4.2 a package.
        var judged = new HashSet<AssemblyFacts.AssemblyLink>();
        var next = new Queue<AssemblyFacts.AssemblyLink>(links?.References ?? []);
        while (next.TryDequeue(out var reference))
        {
            if (found.Contains(reference.Name) || !judged.Add(reference))
                continue;
            // The program decides which .NET runs, also for its libraries.
            var isPart = DotNetParts.Describe(reference.Name, reference.Version, reference.Token, target).IsDotNet;
            // The .NET Framework loads its own parts from the system, whatever lies in the folder.
            if (isPart && target.StartsWith(".NETFramework", StringComparison.Ordinal))
                continue;
            if (Find(reference) is { } fit)
            {
                found.Add(reference.Name);
                assemblies.Add(fit.File);
                foreach (var further in fit.Links.References)
                    next.Enqueue(further);
            }
            else if (!isPart)
            {
                unresolved.Add(reference.Name);
            }
        }
        var config = files.Find(program + ".config");
        var json = hasRuntimeConfig ? files.Find("appsettings.json") : null;
        return new ProgramFileSet(program, assemblies, config ?? json, unresolved.Where(name => !found.Contains(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            StartFiles = StartFiles().ToList(),
            SecondSettingsFile = config is null ? null : json,
        };

        IEnumerable<string> StartFiles()
        {
            var stem = Path.GetFileNameWithoutExtension(program);
            // Without .exe on Linux and macOS.
            if (hasRuntimeConfig)
            {
                foreach (var name in new[] { stem + ".exe", stem })
                {
                    if (files.Find(name) is { } starter && !assemblies.Contains(starter) && IsNative(starter))
                        yield return starter;
                }
            }
            foreach (var extension in new[] { RuntimeConfig, ".deps.json" })
            {
                if (files.Find(stem + extension) is { } file)
                    yield return file;
            }
        }

        string InFolder(string name) => Path.Combine(folder, name);

        AppFileKind KindOf(string name)
        {
            using var stream = new FileStream(InFolder(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return AppFileClassifier.Classify(stream, name).Kind;
        }

        bool IsDotNet(string name) => KindOf(name) == AppFileKind.DotNet;

        bool IsNative(string name)
        {
            try
            {
                return KindOf(name) == AppFileKind.Native;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false; // Nothing depends on it, so it does not stop the analysis.
            }
        }

        // The name is only looked up in the list of files, so one with a path in it leads nowhere.
        (string File, AssemblyFacts.AssemblyLinks Links)? Find(AssemblyFacts.AssemblyLink reference)
        {
            foreach (var extension in new[] { ".dll", ".exe" })
            {
                if (files.Find(reference.Name + extension) is { } file && !assemblies.Contains(file) && !AppInventoryScanner.IsDeviceName(file)
                    && new FileInfo(InFolder(file)).LinkTarget is null
                    && AssemblyFacts.LinksOf(InFolder(file)) is { } links && links.Name.Equals(reference.Name, StringComparison.OrdinalIgnoreCase)
                    && (reference.Token.Length == 0 || reference.Token.Equals(links.Token, StringComparison.OrdinalIgnoreCase)))
                    return (file, links);
            }
            return null;
        }
    }
}
