using System.Security.Cryptography;
using System.Text;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Native;
using Prybar.Native.DotNet;

namespace Prybar.Cli.Commands;

/// <summary>
/// What <c>prybar native analyze --program</c> adds to an application run: the files of one program instead of a whole
/// folder, and a copy of its settings file. That file is data: it is copied and hashed, and never interpreted here.
/// </summary>
internal sealed class NativeProgram
{
    /// <summary>Far more than settings need. A larger file is only listed.</summary>
    internal const int MaxSettingsBytes = 4 * 1024 * 1024;

    private const string SettingsFolder = "native/settings/";
    private const string Selection = "The program was named when the analysis was started. The other files are the assemblies that it refers to, directly or through others, as far as they lie next to it, and the files with which it starts and its settings.";

    private readonly ProgramFileSet _set;
    private readonly string _given;
    private readonly int _otherFiles;
    private byte[]? _settings;
    private string? _settingsCopy;
    private string? _settingsSha256;
    private string? _settingsProblem;
    private string? _earlierFolder;

    private NativeProgram(string folder, string given, ProgramFileSet set)
    {
        (Folder, _given, _set) = (folder, given, set);
        _otherFiles = Math.Max(0, new DirectoryInfo(folder).EnumerateFiles().Count() - set.Assemblies.Count - set.StartFiles.Count
            - (set.SettingsFile is null ? 0 : 1) - (set.SecondSettingsFile is null ? 0 : 1));
    }

    public string Folder { get; }

    /// <exception cref="CliException">The file is not there, cannot be read or is no .NET program.</exception>
    public static NativeProgram Find(FileInfo file)
    {
        if (Directory.Exists(file.FullName))
            throw new CliException($"{file.FullName} is a folder, and --program takes the file of a program. For a whole folder use --app. Nothing was analyzed.");
        if (file.Directory is not { Exists: true })
            throw new CliException($"Folder not found: {file.DirectoryName}. If it is on another computer or drive, check that it is connected. Nothing was analyzed.");
        if (!file.Exists)
            throw new CliException($"File not found: {file.FullName}. Nothing was analyzed.");
        try
        {
            var path = file.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? file.FullName;
            var folder = NativeAppRun.RealPath(Path.GetDirectoryName(path)!);
            return new NativeProgram(folder, Path.GetFileName(path), ProgramFiles.Of(Path.Combine(folder, Path.GetFileName(path))));
        }
        catch (InvalidDataException ex)
        {
            throw new CliException("--program reads .NET programs only for now. For this file use --app or --binary.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"Cannot read {file.FullName} and the files that belong to it: {ex.Message} Nothing was analyzed or changed.", ex);
        }
    }

    /// <summary>
    /// Says why the results in a project must stay, or null. A project holds one program, because the answers of its
    /// owner belong to that program. The same program is a file with the same name in the same folder, also as a new build, or
    /// in another folder with the same content.
    /// </summary>
    /// <param name="program">The program to analyze; null for a whole folder.</param>
    /// <param name="earlier">The inventory in the project.</param>
    /// <param name="stored">The results in the project.</param>
    public static string? WhyNotInProject(NativeProgram? program, AppInventory? earlier, IReadOnlyList<NativeBinaryInfo> stored)
    {
        if (!stored.Any(b => NativeKnowledge.IsAppCopy(b.Path)) && earlier is not { TotalFiles: > 0 })
            return null;
        if (program is null && earlier?.Program is null)
            return null;
        var reason = string.Empty;
        if (program is not null && program._set.Program.Equals(earlier?.Program, AppInventoryScanner.PathComparison))
        {
            if (program.Folder.Equals(earlier!.Folder, AppInventoryScanner.PathComparison))
                return null;
            var copy = earlier.Files.FirstOrDefault(f => f.Path == earlier.Program)?.AnalyzedAs;
            var before = stored.FirstOrDefault(b => b.Path.Equals(copy, StringComparison.OrdinalIgnoreCase))?.Sha256;
            if (before is not null && before.Equals(NativeAppRun.HashOf(Path.Combine(program.Folder, program._set.Program)), StringComparison.OrdinalIgnoreCase))
                return null;
            reason = $" This file is in another folder and {(before is null ? "the earlier one was not analyzed, so nothing shows that both are the same" : "has other content")}. So it counts as another program, also when it is a new version.";
        }
        return $"This project holds the results of {earlier?.Program ?? "a whole folder"}{(reason.Length > 0 ? $" in {earlier!.Folder}" : string.Empty)}, and {(program is null ? "--app" : program._set.Program)} would replace them.{reason} Use a project of its own, or add --accept-missing to replace them. Nothing was analyzed or changed.";
    }

    /// <summary>Lists the files of the program, itself first and its settings last, and reads the settings.</summary>
    public IReadOnlyList<AppFile> List(string projectDirectory, AppInventory? earlier)
    {
        var files = AppInventoryScanner.Describe(Folder, _set.Assemblies).Select((f, at) => at == 0 ? f with { IsMain = true } : f).ToList();
        var isSameFolder = Folder.Equals(earlier?.Folder, AppInventoryScanner.PathComparison);
        _earlierFolder = isSameFolder || earlier?.Program != _set.Program ? null : earlier!.Folder;
        files.AddRange(AppInventoryScanner.Describe(Folder, _set.StartFiles).Select(f => NotCode(f, "starts the program or says with which .NET and libraries it starts; not analyzed")));
        if (_set.SecondSettingsFile is not null)
            files.AddRange(AppInventoryScanner.Describe(Folder, [_set.SecondSettingsFile]).Select(f => NotCode(f, "second settings file of the program, not copied and not read")));
        if (_set.SettingsFile is not null)
            files.Add(ReadSettings(AppInventoryScanner.Describe(Folder, [_set.SettingsFile])[0], isSameFolder && earlier!.Program == _set.Program ? earlier : null, projectDirectory));
        return files;
    }

    /// <summary>A file of the program that is never analyzed as code, whatever its content is.</summary>
    private static AppFile NotCode(AppFile file, string reason) =>
        new() { Path = file.Path, Kind = file.Kind == AppFileKind.Unreadable ? file.Kind : AppFileKind.Other, SizeBytes = file.SizeBytes, NotAnalyzedReason = reason };

    private AppFile ReadSettings(AppFile file, AppInventory? earlier, string projectDirectory)
    {
        if (file.Kind != AppFileKind.Unreadable)
        {
            try
            {
                using var stream = new FileStream(Path.Combine(Folder, file.Path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // The file can grow while it is read, so its length alone does not limit this.
                var content = new byte[Math.Min(stream.Length, MaxSettingsBytes) + 1];
                var length = stream.ReadAtLeast(content, content.Length, throwOnEndOfStream: false);
                if (length > MaxSettingsBytes)
                    return Unread($"settings file, {AppInventoryScanner.TooLarge}{MaxSettingsBytes / (1024 * 1024)} MB, so it was not copied");
                _settings = content[..length];
                _settingsSha256 = Convert.ToHexStringLower(SHA256.HashData(_settings));
                _settingsCopy = $"{SettingsFolder}{_settingsSha256[..16]}-{file.Path}";
                return NotCode(file, AppInventory.SettingsReason);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                file = file with { Kind = AppFileKind.Unreadable, NotAnalyzedReason = "could not be read" };
            }
        }
        if (earlier?.SettingsCopy is { } copy && copy == SettingsFolder + Path.GetFileName(copy) && File.Exists(Path.Combine(projectDirectory, copy)))
        {
            (_settingsCopy, _settingsSha256) = (copy, earlier.SettingsSha256);
            return Unread($"settings file: {file.NotAnalyzedReason}; its copy is from an earlier run");
        }
        return Unread($"settings file: {file.NotAnalyzedReason}");

        AppFile Unread(string reason)
        {
            _settingsProblem = reason;
            return NotCode(file, reason);
        }
    }

    /// <summary>Stores the settings that <see cref="List"/> read. The copy can hold secrets; it stays in the project.</summary>
    public async Task CopySettingsAsync(string projectDirectory, CancellationToken ct)
    {
        if (_settings is null)
            return;
        Directory.CreateDirectory(Path.Combine(projectDirectory, SettingsFolder));
        await AtomicFile.WriteAllBytesAsync(Path.Combine(projectDirectory, _settingsCopy!), _settings, ct).ConfigureAwait(false);
    }

    /// <summary>The folder where ILSpy looks for references, with the files of this program only.</summary>
    /// <returns>Null when it could not be made; <see cref="ReferencesProblem"/> says why.</returns>
    public ProgramReferences? TryCopyReferences(string projectDirectory, CancellationToken ct)
    {
        try
        {
            return new ProgramReferences(Folder, _set, projectDirectory, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReferencesProblem = ex.Message;
            return null;
        }
    }

    /// <summary>With full paths, so for the console only.</summary>
    public string? ReferencesProblem { get; private set; }

    /// <summary>The limitation of source that was made without them.</summary>
    internal const string NoReferences = "ILSpy did not look at the other files of the program, because they could not be copied for it. The source is less exact; --no-cache makes it again.";

    public AppInventory Complete(AppInventory inventory) => inventory with
    {
        Program = _set.Program,
        MainSelection = Selection,
        OtherFiles = _otherFiles,
        SettingsCopy = _settingsCopy,
        SettingsSha256 = _settingsSha256,
    };

    public string Describe()
    {
        var lines = new List<string>();
        if (!_given.Equals(_set.Program, StringComparison.OrdinalIgnoreCase))
            lines.Add($"{_given} only starts {_set.Program}, so that is the program.");
        lines.Add($"Program: {_set.Program} in {Folder}. {AppInventory.DescribeOtherFiles(_otherFiles)}");
        if (_earlierFolder is not null)
            lines.Add($"The earlier results were made from {_set.Program} in {_earlierFolder}.");
        if (_set.Assemblies.Count > 1)
            lines.Add($"It refers to these files next to it: {Some(_set.Assemblies.Skip(1).ToList())}.");
        if (_set.MissingReferences.Count > 0)
            lines.Add($"It also needs these, for which no file that fits lies next to it: {Some(_set.MissingReferences)}.");
        lines.Add(_set.SettingsFile is null ? "No settings file was found." : $"Settings file: {_set.SettingsFile}{(_settingsProblem is null ? string.Empty : $" ({_settingsProblem})")}.");
        if (_set.SecondSettingsFile is not null)
            lines.Add($"There is a second settings file: {_set.SecondSettingsFile} was not copied. The program can use both.");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Questions about what belongs to the program and was not read: id, what it is about, question, next step.</summary>
    public IEnumerable<(string Id, string Context, string Question, string Action)> Questions()
    {
        if (_set.MissingReferences.Count > 0)
        {
            // Another list is another question, because an open one keeps its text.
            var list = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', _set.MissingReferences))))[..8];
            yield return ($"missing-references-{list}", "references", $"What do these assemblies do that {_set.Program} needs? No file that fits lies next to it: {Some(_set.MissingReferences)}.",
                "Look for them where the program is installed, also in the global assembly cache of that computer. Put them next to a copy of the program and run the same command for that copy, or say in the report that they were not read. Those with names of Microsoft can also be parts of a framework that is installed there, such as ASP.NET Core.");
        }
        if (_set.SecondSettingsFile is not null)
        {
            yield return ($"second-settings-{_set.SecondSettingsFile}", _set.SecondSettingsFile, $"Does {_set.Program} use the settings in {_set.SecondSettingsFile} too? Only {_set.SettingsFile} was copied.",
                "Look in the code for what reads settings. If it reads this file, read the file by hand and say in the report that Prybar did not.");
        }
        if (_settingsProblem is not null)
            yield return ($"settings-{_set.SettingsFile}", _set.SettingsFile!, $"Which settings does {_set.Program} use? {_set.SettingsFile} was not read: {_settingsProblem}.", "Close programs that use the file and run the same command again, or read the file by hand.");
    }

    private static string Some(IReadOnlyList<string> names) => string.Join(", ", names.Take(40)) + (names.Count > 40 ? $" and {names.Count - 40} more" : string.Empty);
}
