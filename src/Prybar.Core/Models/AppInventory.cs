namespace Prybar.Core.Models;

/// <summary>What a file in an application folder is, judged by its content.</summary>
public enum AppFileKind
{
    /// <summary>PE, ELF or Mach-O machine code.</summary>
    Native,

    /// <summary>A PE file with a CLI header.</summary>
    DotNet,

    /// <summary>An Electron <c>.asar</c> archive.</summary>
    ElectronArchive,

    /// <summary>The <c>package.json</c> of an Electron application that is not packed. It stands for the folder it is in.</summary>
    ElectronFolder,

    /// <summary>An Android package (<c>.apk</c>).</summary>
    Android,

    /// <summary>A Java archive (<c>.jar</c>).</summary>
    Java,

    /// <summary>A text file that the system can start, such as <c>.bat</c> or <c>.sh</c>.</summary>
    Script,

    Other,

    /// <summary>A file, folder or link that was not opened or could not be read.</summary>
    Unreadable,
}

public sealed record AppFile
{
    /// <summary>Path relative to the application folder, with forward slashes.</summary>
    public required string Path { get; init; }
    public required AppFileKind Kind { get; init; }
    public long SizeBytes { get; init; }
    public BinaryFormat? Format { get; init; }
    public string? Architecture { get; init; }
    public int? Bitness { get; init; }

    /// <summary>What the content says the file is: "window program", "library", "driver", "start script", ...</summary>
    public string? Role { get; init; }

    /// <summary>Description, product and company from the version information in the file; not checked by anyone.</summary>
    public string? StatedAs { get; init; }

    /// <summary>A .NET program published as a single file: a native host with the .NET code inside.</summary>
    public bool IsDotNetBundle { get; init; }

    /// <summary>Taken for a main program of the application; <see cref="AppInventory.MainSelection"/> says how.</summary>
    public bool IsMain { get; init; }

    /// <summary><see cref="NativeBinaryInfo.Path"/> of the analysis of this file; null when it was not analyzed.</summary>
    public string? AnalyzedAs { get; init; }

    /// <summary>The tools that read the file, such as "zword" or "dotnet-metadata, ilspycmd".</summary>
    public string? AnalyzedBy { get; init; }

    /// <summary>The last run did not analyze this file again; the results are from a run before, on the same bytes.</summary>
    public bool FromEarlierRun { get; init; }

    public string? NotAnalyzedReason { get; init; }
}

/// <summary>The files of one application folder, or of one program in it (<c>knowledge/app-inventory.json</c>).</summary>
public sealed record AppInventory
{
    /// <summary>Why the settings file of a program has no analysis of its own, for <see cref="AppFile.NotAnalyzedReason"/>. Its copy is read by other commands.</summary>
    public const string SettingsReason = "settings file of the program, copied and not analyzed";

    public required string Folder { get; init; }

    /// <summary>File name of the one program that was analyzed with its own files; null for a whole folder.</summary>
    public string? Program { get; init; }

    /// <summary>The copy of the program's settings file, relative to the project. It can hold secrets, so it is never exported.</summary>
    public string? SettingsCopy { get; init; }
    public string? SettingsSha256 { get; init; }

    /// <summary>Files next to the program that do not belong to it. They are counted, not listed and not read.</summary>
    public int OtherFiles { get; init; }

    /// <summary>A sentence about <see cref="OtherFiles"/>, for everything that is about one program.</summary>
    public static string DescribeOtherFiles(int count) => count switch
    {
        0 => "There are no other files in the same folder.",
        1 => "1 other file in the same folder was not read.",
        _ => $"{count} other files in the same folder were not read.",
    };

    public DateTimeOffset ScannedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>At most this many files of each kind (native, .NET, Electron) were analyzed.</summary>
    public int MaxFiles { get; init; }

    public string MainSelection { get; init; } = string.Empty;
    public int TotalFiles { get; init; }
    public IReadOnlyDictionary<AppFileKind, int> KindCounts { get; init; } = new Dictionary<AppFileKind, int>();

    /// <summary>
    /// The run that wrote this did not reach its end. Results of the finished files are saved; the others have the
    /// reason <see cref="NotReachedReason"/>, or results of an earlier run.
    /// </summary>
    public bool IsUnfinished { get; init; }

    /// <summary>How many files the unfinished run left, those with results of an earlier run included.</summary>
    public int NotReached { get; init; }

    public const string NotReachedReason = "not reached: the run was stopped, or is still going on";

    /// <summary>Number of files not analyzed, by reason. Covers every file, also those not in <see cref="Files"/>.</summary>
    public IReadOnlyDictionary<string, int> NotAnalyzed { get; init; } = new Dictionary<string, int>();

    /// <summary>The folder with the JavaScript of an Electron application that is not packed into an archive.</summary>
    public string? UnpackedElectronApp { get; init; }

    /// <summary>Main programs first, then other code files, then the rest.</summary>
    public IReadOnlyList<AppFile> Files { get; init; } = [];

    /// <summary>Files left out of <see cref="Files"/> because there are very many; they are counted in <see cref="NotAnalyzed"/>.</summary>
    public int FilesNotListed { get; init; }
}
