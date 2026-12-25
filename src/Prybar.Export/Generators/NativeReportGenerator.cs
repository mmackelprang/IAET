using System.Text;
using Prybar.Core.Models;
using Prybar.Native;

namespace Prybar.Export.Generators;

/// <summary>
/// Writes a Markdown document about an executable or application folder for a person to read. Every statement is
/// labelled as observed, derived or inferred, and what could not be found out has a section of its own.
/// </summary>
public static class NativeReportGenerator
{
    /// <summary>For the command output next to the report and the prompt.</summary>
    public const string RedactionNotice = SecretRedactor.Notice;

    private const int MaxFiles = 60;
    private const int MaxLibraries = 60;
    private const int MaxExports = 150;
    private const int MaxTexts = 12;
    private const int MaxQuotedText = 6_000;
    private const int MaxTextLine = 600;
    private const int MaxLargest = 5;
    private const int MaxFunctions = 10;
    private const int MaxDetailedBinaries = 10;
    private const int MaxNamespaces = 12;
    private const int MaxPackages = 100;

    public static string Generate(string projectName, NativeKnowledge knowledge)
    {
        ArgumentNullException.ThrowIfNull(projectName);
        ArgumentNullException.ThrowIfNull(knowledge);
        return new Writer(projectName, knowledge).Write();
    }

    private sealed class Writer(string projectName, NativeKnowledge knowledge)
    {
        private readonly StringBuilder _sb = new();
        private readonly IReadOnlyList<NativeBinaryInfo> _binaries = knowledge.Binaries;
        private readonly AppInventory? _app = knowledge.Inventory;

        /// <summary>Without copies of the same file, which would only repeat the details.</summary>
        private readonly List<NativeBinaryInfo> _distinct = knowledge.Binaries.DistinctBy(b => b.Sha256).ToList();

        /// <summary>Texts quoted in the overview, which the list of texts does not repeat.</summary>
        private readonly HashSet<string> _quoted = new(StringComparer.Ordinal);

        public string Write()
        {
            Line($"# {NativeFacts.Prose(projectName)}: what its files show");
            Line();
            if (_app?.Program is { } program)
                Line($"Program: {NativeFacts.Prose(program)}. {AppInventory.DescribeOtherFiles(_app.OtherFiles)}\n");
            Line("Prybar made this document by reading the files. Nothing was run. Names and texts in `code style` are quoted from the files and may be wrong or misleading.");
            Line();
            Line("Values that look like credentials are replaced with `[REDACTED]`. This is best effort: **read this document for secrets before you share it.**");
            Line();
            Line("| Label | Meaning |");
            Line("|---|---|");
            Line("| **Observed** | Is in the file itself, such as an import table or a text |");
            Line("| **Derived** | Worked out from the code by a tool, such as a list of functions or C# source |");
            Line("| **Inferred** | A conclusion that fits the evidence but can be wrong |");
            Line();
            foreach (var problem in knowledge.Problems)
                Line($"> **Incomplete:** {NativeFacts.Prose(problem)}\n");

            Overview();
            Packages();
            Files();
            Libraries();
            DotNet();
            Exports();
            Texts();
            Functions();
            NotKnown();
            Method();
            return _sb.ToString();
        }

        private void Line(string text = "") => _sb.Append(text).Append('\n');

        private string Name(NativeBinaryInfo binary) => NativeFacts.Code(knowledge.DisplayName(binary)) + OutsideApp(binary);

        private string NameInTable(NativeBinaryInfo binary) => NativeFacts.CodeInTable(knowledge.DisplayName(binary)) + OutsideApp(binary);

        private string OutsideApp(NativeBinaryInfo binary) => knowledge.IsOutsideApp(binary) ? NativeKnowledge.OutsideAppRemark : string.Empty;

        private static string More(int total, int shown, string singular, string? plural = null) => total > shown
            ? $" {NativeFacts.Count(total - shown, "more " + singular, "more " + (plural ?? singular + "s"))} {(total - shown == 1 ? "is" : "are")} in the knowledge files."
            : string.Empty;

        /// <summary>", and 3 more" for a list in a sentence that shows only its start.</summary>
        private static string AndMore(int total, int shown) => total > shown ? $" and {total - shown} more" : string.Empty;

        // ------------------------------------------------------------------

        private void Overview()
        {
            Line("## Overview");
            Line();
            if (knowledge.Unfinished is { } unfinished)
                Line($"- **Incomplete:** {unfinished} Run `prybar native analyze` again.");
            if (_app is not null)
            {
                var kinds = _app.KindCounts.Select(k => KindCount(k.Key, k.Value));
                Line(_app.Program is not null ? $"- **Observed:** {NativeFacts.Count(_app.TotalFiles, "file")} {(_app.TotalFiles == 1 ? "belongs" : "belong")} to the program: {string.Join(", ", kinds)}."
                    : $"- **Observed:** The folder {NativeFacts.Code(NativeFacts.FileName(_app.Folder) is { Length: > 0 } folder ? folder : _app.Folder)} holds {NativeFacts.Count(_app.TotalFiles, "file")}: {string.Join(", ", kinds)}.");
                var main = _app.Files.Where(f => f.IsMain).ToList();
                var unread = _app.KindCounts.GetValueOrDefault(AppFileKind.Unreadable);
                var programs = AppFileClassifier.UnsupportedProgramReasons.Where(_app.NotAnalyzed.ContainsKey).Select(r => $"{NativeFacts.Count(_app.NotAnalyzed[r], "file")} ({r})").ToList();
                Line(main.Count == 0
                    ? programs.Count > 0
                        ? $"- **Observed:** No program file that Prybar can read was found, but these may be programs: {string.Join("; ", programs)}{(unread > 0 ? $"; {NativeFacts.Count(unread, "file")} could not be opened" : string.Empty)}."
                        : $"- **Observed:** No program file was found{(unread > 0 ? $", but {NativeFacts.Count(unread, "file")} could not be opened and may be one" : ", only libraries or other files")}."
                    : _app.Program is not null ? $"- **Observed:** The program is {DescribeProgram(main[0])}. It was named when the analysis was started."
                    : $"- **Inferred:** {(main.Count == 1 ? "The main program is" : "The main programs are")} {string.Join(", ", main.Take(8).Select(DescribeProgram))}{(main.Count > 8 ? $" and {main.Count - 8} more" : string.Empty)}. This is a guess from the file layout; see [Files](#files).");
                foreach (var file in main.Where(f => f.StatedAs is not null).Take(8))
                    Line($"- **Observed:** The version information in {NativeFacts.Code(file.Path)} calls it {NativeFacts.Code(file.StatedAs!)}.");
                if (main.Count(f => f.StatedAs is not null) is > 8 and var stated)
                    Line($"- The names that {NativeFacts.Count(stated - 8, "more main program")} state are in the knowledge files.");
                Runtimes(main);
                JavaAndScripts(main);
                var foreign = _binaries.Where(knowledge.IsOutsideApp).ToList();
                if (foreign.Count > 0)
                    Line($"- **Not part of the application:** This project also holds the analysis of {string.Join(", ", foreign.Take(8).Select(b => NativeFacts.Code(knowledge.DisplayName(b))))}{AndMore(foreign.Count, 8)}, analyzed on its own or from an APK.");
            }
            else if (_binaries.Count == 0)
            {
                Line("- No file was analyzed.");
            }
            else
            {
                Line($"- **Observed:** {_binaries.Count} {(_binaries.Count == 1 ? "file was" : "files were")} analyzed: {string.Join(", ", _binaries.Take(8).Select(b => $"{Name(b)} ({NativeFacts.DescribeMachine(b)})"))}{(_binaries.Count > 8 ? $" and {_binaries.Count - 8} more" : string.Empty)}.");
            }

            var application = _binaries.Where(b => !knowledge.IsOutsideApp(b)).ToList();
            var uses = application.Select(b => (Binary: b, Used: OwnLibraries(b))).Where(x => x.Used.Count > 0).ToList();
            foreach (var (binary, used) in uses.Take(MaxDetailedBinaries))
                Line($"- **Inferred:** {Name(binary)} uses {string.Join(", ", used.Select(u => NativeFacts.Code(u)))}{(_app is null ? ", which was analyzed too" : " from the same application")}. It asks for a library with that name.");
            if (uses.Count > MaxDetailedBinaries)
                Line($"- {uses.Count - MaxDetailedBinaries} more files use a library of their own; see [Libraries](#libraries-it-uses).");

            // An uninstaller says nothing about what the application itself does.
            var central = application.Where(b => _app?.Program is not null || knowledge.FileOf(b) is not { } file || !AppInventoryScanner.IsSupporting(file)).ToList();
            var purposes = (central.Count > 0 ? central : application).SelectMany(b => b.NeededLibraries)
                .Select(l => (Library: NativeFacts.FileName(l), Purpose: NativeFacts.PurposeOf(l)))
                .Where(x => x.Purpose is not null && x.Purpose != NativeFacts.GeneralPurpose)
                .GroupBy(x => x.Purpose!, x => x.Library, StringComparer.Ordinal)
                .Select(g => (Purpose: g.Key, Libraries: g.Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
                .Select(g => $"{g.Purpose} ({string.Join(", ", g.Libraries.Take(3).Select(l => NativeFacts.Code(l)))}{AndMore(g.Libraries.Count, 3)})")
                .ToList();
            if (purposes.Count > 0)
                Line($"- **Inferred:** The libraries it uses are usually for: {string.Join("; ", purposes)}.");
            foreach (var copies in _binaries.GroupBy(b => b.Sha256, StringComparer.Ordinal).Where(g => g.Count() > 1))
                Line($"- **Observed:** {string.Join(" and ", copies.Take(5).Select(Name))}{AndMore(copies.Count(), 5)} are identical. The details below cover only the first.");
            var exporting = _binaries.Where(b => b.Exports.Count > 0).ToList();
            if (exporting.Count > 0)
                Line($"- **Observed:** Functions offered to other programs: {string.Join(", ", exporting.Take(8).Select(b => $"{b.Exports.Count} by {Name(b)}"))}{(exporting.Count > 8 ? $" and more by {exporting.Count - 8} other files" : string.Empty)}.");
            var bindings = _distinct.Sum(b => b.JniBindings.Count);
            if (bindings > 0)
                Line($"- **Observed:** {NativeFacts.Count(bindings, "function")} can be called from Java by name. The list is in the knowledge files.");
            var uuids = NativeFacts.BluetoothIds(_distinct);
            if (uuids > 0)
                Line($"- **Observed:** The files hold {NativeFacts.Count(uuids, "text")} in the form of a standard Bluetooth identifier. The list is in the knowledge files.");
            Line();
            SelfDescriptions();
        }

        private void Runtimes(List<AppFile> main)
        {
            var dotNet = _app!.Files.Where(f => f.Kind == AppFileKind.DotNet).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var starter in main.Where(f => f.Kind == AppFileKind.Native))
            {
                var assembly = (starter.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? starter.Path[..^4] : starter.Path) + ".dll";
                if (dotNet.Contains(assembly))
                    Line($"- **Inferred:** {NativeFacts.Code(starter.Path)} only starts the .NET program in {NativeFacts.Code(assembly)}. The logic of the application is there, {Covered(ResultOf(assembly))}.");
            }
            foreach (var bundle in _app.Files.Where(f => f.IsDotNetBundle))
                Line($"- **Observed:** {NativeFacts.Code(bundle.Path)} is a .NET program packed into a single file. Its own code is .NET code inside that file, {Covered(ResultOf(bundle.Path))}. What is listed for its machine code is mostly the .NET runtime.");
            if (main.Any(f => f.Kind == AppFileKind.DotNet))
                Line($"- **Observed:** A main program is a .NET file, {Covered(main.Where(f => f.Kind == AppFileKind.DotNet).Select(f => ResultOf(f.Path)).FirstOrDefault(r => r is not null))}.");
            var scripts = _binaries.Any(b => b.Kind is AppFileKind.ElectronArchive or AppFileKind.ElectronFolder)
                ? "Addresses in it are under [Notable texts and addresses](#notable-texts-and-addresses). This document does not cover what else it does."
                : "This document does not cover it.";
            if (_app.UnpackedElectronApp is not null)
                Line($"- **Inferred:** This is an Electron application: a web page in a browser window of its own. Its logic is mostly JavaScript in the folder {NativeFacts.Code(_app.UnpackedElectronApp)}. {scripts}");
            else if (_app.KindCounts.GetValueOrDefault(AppFileKind.ElectronArchive) > 0)
                Line($"- **Inferred:** This is an Electron application: a web page in a browser window of its own. Its logic is mostly JavaScript in the archive. {scripts}");
            if (_app.KindCounts.GetValueOrDefault(AppFileKind.Android) is > 0 and var packages)
                Line($"- **Observed:** {NativeFacts.Count(packages, "file")} {(packages == 1 ? "is an Android package" : "are Android packages")}. This document does not cover the code in it; `prybar apk` reads it.");
        }

        private NativeBinaryInfo? ResultOf(string path) => _app!.Files.FirstOrDefault(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase))?.AnalyzedAs is { } copy
            ? _binaries.FirstOrDefault(b => b.Path.Equals(copy, StringComparison.OrdinalIgnoreCase)) : null;

        private static string Covered(NativeBinaryInfo? result) => result is { TypeTotal: > 0 } ? "described under [.NET code](#net-code)" : "and this document does not cover it";

        /// <summary>From <c>package.json</c>, whose text the author of the application chose.</summary>
        private void Packages()
        {
            var packages = _distinct.Where(b => b.Package is not null).ToList();
            var dotNet = _distinct.Where(b => b.Assemblies.Count > 0).ToList();
            if (packages.Count + dotNet.Count == 0)
                return;
            Line("## What it is built from");
            Line();
            if (dotNet.Count > 0)
                Assemblies(dotNet);
            if (packages.Count == 0)
                return;
            Line("**Observed** in `package.json`. The author wrote it, and nothing here checks it. Packages that were merged into the scripts can be missing.");
            Line();
            foreach (var (binary, package) in packages.Take(MaxDetailedBinaries).Select(b => (b, b.Package!)))
            {
                Line($"### {Name(binary)}");
                Line();
                foreach (var (label, text) in new[] { ("Name", package.Name), ("Version", package.Version), ("Description", package.Description), ("First script", package.Main) })
                {
                    if (text is not null)
                        Line($"- {label}: {NativeFacts.Code(text, 300)}");
                }
                Line(package.DependencyTotal == 0 ? "- Packages: none listed." : $"- {NativeFacts.Count(package.DependencyTotal, "package")}: {string.Join(", ", package.Dependencies.Take(MaxPackages).Select(d => NativeFacts.Code($"{d.Name} {d.Version}".TrimEnd(), 100)))}.{More(package.DependencyTotal, Math.Min(MaxPackages, package.Dependencies.Count), "package")}");
                Line();
            }
            if (packages.Count > MaxDetailedBinaries)
                Line($"The packages of {NativeFacts.Count(packages.Count - MaxDetailedBinaries, "more file")} are in the knowledge files.\n");
        }

        /// <summary>From the metadata of .NET files. The parts of .NET itself show what kind of program it is.</summary>
        private void Assemblies(List<NativeBinaryInfo> files)
        {
            Line("**Observed** in the metadata of the .NET files: the target framework, and the assemblies each file was built against, with their versions. The application can come with other versions. Which of them are parts of .NET is **inferred** from the name, the version and the public key token.");
            Line();
            foreach (var binary in files.Take(MaxFiles))
            {
                Line($"### {Name(binary)}: .NET");
                Line();
                foreach (var assembly in binary.Assemblies)
                {
                    var own = assembly.References.Where(r => r is { IsDotNet: false, CanBePackage: false }).ToList();
                    var open = assembly.References.Where(r => r.CanBePackage).ToList();
                    var parts = assembly.References.Where(r => r.IsDotNet).ToList();
                    Line($"- {NativeFacts.Code($"{assembly.Name} {assembly.Version}".TrimEnd(), 150)}, built for {NativeFacts.Prose(NativeFacts.TargetFramework(assembly))}. "
                        + (assembly.ReferenceTotal == 0 ? "It refers to no other assembly."
                            : $"Libraries: {(own.Count == 0 ? "none" : List(own))}.{(open.Count == 0 ? string.Empty : $" From Microsoft, can be a package: {List(open)}.")} Parts of .NET: {(parts.Count == 0 ? "none" : List(parts))}.")
                        + (assembly.ReferenceTotal > assembly.References.Count ? $" {assembly.ReferenceTotal - assembly.References.Count} more references were not stored." : string.Empty));
                }
                Line();
            }
            if (files.Count > MaxFiles)
                Line($"The references of {NativeFacts.Count(files.Count - MaxFiles, "more file")} are in the knowledge files.\n");

            static string List(List<AssemblyReferenceInfo> references) =>
                string.Join(", ", references.Take(MaxPackages).Select(r => NativeFacts.Code($"{r.Name} {r.Version}", 100))) + AndMore(references.Count, MaxPackages);
        }

        private void DotNet()
        {
            var files = _distinct.Where(b => b.TypeTotal > 0 || b.SourceFolder is not null).ToList();
            if (files.Count == 0)
                return;
            Line("## .NET code");
            Line();
            Line("Types and calls into native libraries are **observed** in the metadata. The C# source is **derived** by ILSpy: a reconstruction without the original comments. It is in the project folder, not in this document.");
            Line();
            foreach (var binary in files.Take(MaxFiles))
            {
                Line($"### {Name(binary)}: {NativeFacts.Count(binary.TypeTotal, "type")}");
                Line();
                var spaces = NativeFacts.Namespaces(binary);
                if (spaces.Count > 0)
                    Line($"- Types by namespace or outer type: {string.Join(", ", spaces.Take(MaxNamespaces).Select(n => $"{NativeFacts.Code(n.Name, 100)} ({n.Types})"))}{AndMore(spaces.Count, MaxNamespaces)}.");
                var calls = binary.Imports.Where(i => i.DeclaredBy is not null).ToList();
                if (calls.Count > 0)
                    Line($"- Declares {NativeFacts.Count(calls.Count, "function")} of native libraries (P/Invoke): {string.Join(", ", calls.Take(MaxNamespaces).Select(i => $"{NativeFacts.Code(i.Name, 80)} in {NativeFacts.Code(i.Library ?? "unknown", 80)}, declared by {NativeFacts.Code(i.DeclaredBy!, 120)}"))}{AndMore(calls.Count, MaxNamespaces)}.");
                Line(binary.SourceFolder is null
                    ? "- There is no C# source; see [What is not known](#what-is-not-known)."
                    : $"- {HttpCalls(binary)}\n- C# source: {NativeFacts.Count(binary.SourceFileCount, "file")} in {NativeFacts.Code(binary.SourceFolder, 300)}. Do not build it: code from an unknown program can run commands.");
                Line();
            }
            if (files.Count > MaxFiles)
                Line($"{NativeFacts.Count(files.Count - MaxFiles, "more .NET file")} {(files.Count - MaxFiles == 1 ? "is" : "are")} in the knowledge files.\n");
        }

        /// <summary>That none was recognized must not read like "it makes none".</summary>
        private static string HttpCalls(NativeBinaryInfo binary)
        {
            var calls = binary.Urls.Count(u => u.HttpMethod is not null);
            var paths = NativeFacts.ServerPaths(binary);
            return (calls > 0 ? $"HTTP calls recognized (**inferred**): {calls}. There can be more, with addresses that are built from variables." : "HTTP calls: none recognized. This does not mean that it makes none: an address that is built from variables, or a client class of its own, is not recognized.")
                + (paths.Count == 0 ? string.Empty : $" Paths that seem to be sent to a server (**inferred**, method not known): {string.Join(", ", paths.Take(MaxServerPaths).Select(u => NativeFacts.Code(u.Url, 200)))}{AndMore(paths.Count, MaxServerPaths)}.")
                + (NativeFacts.MarksIn(paths.Take(MaxServerPaths)) is { } marks ? " " + marks : string.Empty);
        }

        private const int MaxServerPaths = 15;

        private void JavaAndScripts(List<AppFile> main)
        {
            var archives = _app!.Files.Where(f => f.Kind == AppFileKind.Java).OrderByDescending(f => f.SizeBytes).ToList();
            if (main.Count == 0 || main.Any(f => f.Kind is not (AppFileKind.Script or AppFileKind.Java)))
                return;
            if (archives.Count > 0)
                Line($"- **Inferred:** This seems to be a Java application: it is started by {(main[0].Kind == AppFileKind.Script ? "a script" : "a Java archive")}, and its largest Java archive is {NativeFacts.Code(archives[0].Path)} ({NativeFacts.Size(archives[0].SizeBytes)}). This document does not cover Java code. A Java decompiler can read it.");
            else
                Line("- **Inferred:** This application is started by a script, which is text that you can read yourself. This document does not cover it.");
        }

        private static string DescribeProgram(AppFile file)
        {
            if (file.Kind is AppFileKind.Script or AppFileKind.Java)
                return $"{NativeFacts.Code(file.Path)} ({file.Role})";
            var machine = file.Kind == AppFileKind.DotNet ? ".NET" : $"{(file.Bitness > 0 ? $"{file.Bitness}-bit " : string.Empty)}{file.Architecture}";
            return $"{NativeFacts.Code(file.Path)} ({file.Role}, {machine})";
        }

        private List<string> OwnLibraries(NativeBinaryInfo binary)
        {
            var own = OwnFiles();
            return binary.NeededLibraries.Select(NativeFacts.FileName).Where(own.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private HashSet<string> OwnFiles() =>
            (_app?.Files.Where(f => f.Kind is AppFileKind.Native or AppFileKind.DotNet).Select(f => f.Path) ?? _binaries.Select(b => b.Path)).Select(NativeFacts.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        private void SelfDescriptions()
        {
            var texts = _distinct
                .SelectMany(b => NativeFacts.NotableStrings(b).Where(NativeFacts.IsSelfDescription).Take(2).Select(s => (Binary: b, Text: s)))
                .DistinctBy(x => x.Text)
                .Take(5)
                .ToList();
            if (texts.Count == 0)
                return;
            Line("### In its own words");
            Line();
            Line("**Observed:** These texts are in the files. The author wrote them, and nothing here checks them. A text that was cut says so at its end.");
            Line();
            NativeBinaryInfo? previous = null;
            foreach (var (binary, text) in texts)
            {
                _quoted.Add(text);
                if (binary != previous)
                    Line($"{Name(binary)}:\n");
                previous = binary;
                var shown = NativeFacts.Redact(text).Trim();
                Line(NativeFacts.Fence(shown.Length > MaxQuotedText ? $"{shown[..MaxQuotedText]}\n(cut by Prybar, {shown.Length} characters in all)" : shown));
                Line();
            }
        }

        private void Files()
        {
            if (_app is null)
                return;
            Line("## Files");
            Line();
            Line($"{(_app.Program is null ? "**Observed**, except for the main programs, which are **inferred**." : "**Observed**.")} {NativeFacts.Prose(_app.MainSelection)}");
            Line();
            var code = _app.Files.Where(f => f.Kind != AppFileKind.Other).ToList();
            if (code.Count > 0)
            {
                Line("| File | What it is | Size | Analyzed |");
                Line("|---|---|---|---|");
                foreach (var file in code.Take(MaxFiles))
                {
                    var stated = file.StatedAs is null || file.IsMain ? string.Empty : $"; calls itself {NativeFacts.CodeInTable(file.StatedAs, 100)}";
                    Line($"| {NativeFacts.CodeInTable(file.Path)} | {(file.IsMain ? "**Main** " : string.Empty)}{DescribeFile(file)}{stated} | {(file.Kind == AppFileKind.Unreadable ? "unknown" : NativeFacts.Size(file.SizeBytes))} | {(file.AnalyzedAs is not null ? Analyzed(file) : $"no: {NativeFacts.Prose(file.NotAnalyzedReason ?? "unknown")}")} |");
                }
                Line();
                if (code.Count > MaxFiles)
                    Line($"The table shows {MaxFiles} files.{More(code.Count, MaxFiles, "file")}\n");
            }
            if (_app.NotAnalyzed.Count > 0)
            {
                if (_app.FilesNotListed > 0)
                    Line($"The knowledge files list {_app.Files.Count} files and only count the other {_app.FilesNotListed}.\n");
                var others = _app.Files.Where(f => f.Kind == AppFileKind.Other && f.SizeBytes > 0).OrderByDescending(f => f.SizeBytes).ToList();
                if (others.Count > 0)
                    Line($"The largest other files: {string.Join(", ", others.Take(MaxLargest).Select(f => $"{NativeFacts.Code(f.Path)} ({NativeFacts.Size(f.SizeBytes)})"))}{AndMore(others.Count, MaxLargest)}.\n");
                Line("All files that were not analyzed, by reason:");
                Line();
                foreach (var (reason, count) in _app.NotAnalyzed)
                    Line($"- {count}: {NativeFacts.Prose(reason)}");
                Line();
            }
        }

        private string Analyzed(AppFile file)
        {
            var problem = _binaries.FirstOrDefault(b => b.Path.Equals(file.AnalyzedAs, StringComparison.OrdinalIgnoreCase)) is { } binary ? NativeBinaryAnalyzer.ProblemOf(binary) : null;
            return (problem is null ? "yes" : "only in part: " + problem) + (file.AnalyzedBy is null ? string.Empty : $", by {NativeFacts.Prose(file.AnalyzedBy)}") + (file.FromEarlierRun ? ", in an earlier run" : string.Empty);
        }

        private static string DescribeFile(AppFile file) => file.Kind switch
        {
            AppFileKind.Native => $"{file.Role ?? "native code"}, {NativeFacts.FormatName(file.Format)}, {file.Architecture}",
            AppFileKind.DotNet => $".NET {file.Role}",
            AppFileKind.ElectronArchive => "Electron archive",
            AppFileKind.ElectronFolder => "unpacked Electron application",
            AppFileKind.Android => "Android package",
            AppFileKind.Java or AppFileKind.Script => file.Role ?? "script",
            _ => "not opened",
        };

        private static string KindCount(AppFileKind kind, int count) => kind switch
        {
            AppFileKind.Native => $"{count} with native code",
            AppFileKind.DotNet => $"{count} with .NET code",
            AppFileKind.ElectronArchive => NativeFacts.Count(count, "Electron archive"),
            AppFileKind.ElectronFolder => NativeFacts.Count(count, "unpacked Electron application"),
            AppFileKind.Android => NativeFacts.Count(count, "Android package"),
            AppFileKind.Java => NativeFacts.Count(count, "Java archive"),
            AppFileKind.Script => NativeFacts.Count(count, "script"),
            AppFileKind.Unreadable => $"{count} not opened",
            _ => $"{count} other",
        };

        // ------------------------------------------------------------------

        private void Libraries()
        {
            Line("## Libraries it uses");
            Line();
            var own = OwnFiles();
            var uses = _binaries
                .SelectMany(b => b.NeededLibraries.Select(l => (Library: l, Binary: b)))
                .GroupBy(x => x.Library, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => NativeFacts.PurposeOf(g.Key) switch { NativeFacts.GeneralPurpose => 2, null => 1, _ => 0 })
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (uses.Count == 0)
            {
                Line(_distinct.Any(b => b.Assemblies.Count > 0)
                    ? "No native libraries were found. The .NET assemblies are under [What it is built from](#what-it-is-built-from)."
                    : "No library list was read. That does not prove that there is none; see [What is not known](#what-is-not-known).");
                Line();
            }
            else
            {
                Line("The libraries and functions are **observed**. The last column is **inferred** from the library name alone. A listed function can be called; it need not be.");
                Line();
                Line("| Library | Used by | Functions it takes from it | Usually for |");
                Line("|---|---|---|---|");
                foreach (var use in uses.Take(MaxLibraries))
                {
                    var functions = use.SelectMany(x => x.Binary.Imports).Where(i => use.Key.Equals(i.Library, StringComparison.OrdinalIgnoreCase))
                        .Select(i => i.Name).Distinct(StringComparer.Ordinal).ToList();
                    var users = use.Select(x => x.Binary).Distinct().ToList();
                    var examples = functions.Count == 0
                        ? "not recorded per library"
                        : $"{functions.Count}: {string.Join(", ", functions.Take(5).Select(f => NativeFacts.CodeInTable(f, 60)))}{(functions.Count > 5 ? ", ..." : string.Empty)}";
                    Line($"| {NativeFacts.CodeInTable(use.Key, 80)} | {string.Join(", ", users.Take(3).Select(NameInTable))}{(users.Count > 3 ? $" and {users.Count - 3} more" : string.Empty)} | {examples} | {(own.Contains(NativeFacts.FileName(use.Key)) ? (_app is null ? "analyzed here; " : "a file of this application has this name; ") : string.Empty)}{NativeFacts.PurposeOf(use.Key) ?? "unknown"} |");
                }
                Line();
                if (uses.Count > MaxLibraries)
                    Line($"The table shows {MaxLibraries} libraries.{More(uses.Count, MaxLibraries, "library", "libraries")}\n");
            }

            var embedded = _distinct.SelectMany(b => b.Libraries.Select(l => (Binary: b, Library: l))).ToList();
            if (embedded.Count == 0)
                return;
            Line("Known open source code that seems to be used or built in, **inferred** from texts and names:");
            Line();
            foreach (var (binary, library) in embedded.Take(MaxLibraries))
                Line($"- {NativeFacts.Prose(library.Library)}{(library.Version is null ? string.Empty : $" {NativeFacts.Prose(library.Version)}")} in {Name(binary)}, {ConfidenceName(library.Confidence)} confidence ({string.Join(", ", library.MatchedIndicators.Take(3).Select(i => NativeFacts.Code(i, 60)))}{AndMore(library.MatchedIndicators.Count, 3)})");
            if (embedded.Count > MaxLibraries)
                Line($"-{More(embedded.Count, MaxLibraries, "entry", "entries")}");
            Line();
        }

        private static string ConfidenceName(ConfidenceLevel confidence) => confidence switch
        {
            ConfidenceLevel.High => "high",
            ConfidenceLevel.Medium => "medium",
            _ => "low",
        };

        private void Exports()
        {
            Line("## Functions it offers to other programs");
            Line();
            var exporting = _distinct.Where(b => b.Exports.Count > 0).ToList();
            if (exporting.Count == 0)
            {
                Line("No exported functions were found in the analyzed files. If the import and export tables were not read, [What is not known](#what-is-not-known) says so.");
                Line();
                return;
            }
            Line("**Observed** in the export tables. A name is a hint about the purpose, not proof. Parameters are not part of these tables.");
            Line();
            foreach (var binary in exporting)
            {
                Line($"### {Name(binary)}: {binary.Exports.Count}");
                Line();
                var exports = NativeFacts.WithoutAliases(binary.Exports);
                var names = exports.OrderBy(e => e.Name, StringComparer.Ordinal).Take(MaxExports)
                    .Select(e => NativeFacts.Code(e.Name, 100) + (e.ForwardsTo is null ? string.Empty : $" (passed on to {NativeFacts.Code(e.ForwardsTo, 100)})"));
                Line($"{string.Join(", ", names)}.{More(exports.Count, MaxExports, "name")}");
                if (exports.Count < binary.Exports.Count)
                    Line($"\nNot shown: {NativeFacts.Count(binary.Exports.Count - exports.Count, "second name")} of the same functions, such as `name@8`.");
                Line();
            }
        }

        private void Texts()
        {
            Line("## Notable texts and addresses");
            Line();
            var urls = _distinct.SelectMany(b => b.Urls.Select(u => (Binary: b, Url: u)))
                .Where(x => x.Url.Confidence != ConfidenceLevel.Low)
                .GroupBy(x => NativeFacts.Address(x.Url), StringComparer.Ordinal)
                .OrderBy(g => g.First().Url.HttpMethod is null ? 1 : 0).ToList();
            // The section about .NET code shows the paths, as many as it has room for.
            var doubtful = _distinct.Sum(b => b.Urls.Count(u => u.Confidence == ConfidenceLevel.Low) - NativeFacts.ServerPaths(b).Take(MaxServerPaths).Count(u => u.Confidence == ConfidenceLevel.Low));
            if (urls.Count > 0)
            {
                Line("**Observed** web addresses. They are in the file; that does not show that the program contacts them.");
                if (urls.Any(u => u.First().Url.HttpMethod is not null))
                    Line("\nAn HTTP method in front is **inferred** from the name of the call around the address. A path without a server belongs to a base address that is set elsewhere.");
                if (NativeFacts.MarksIn(urls.Take(40).Select(u => u.First().Url)) is { } marks)
                    Line("\n" + marks);
                Line();
                foreach (var url in urls.Take(40))
                    Line($"- {NativeFacts.Code(url.Key)} in {string.Join(", ", url.Select(x => x.Binary).Distinct().Take(3).Select(Name))}{AndMore(url.Select(x => x.Binary).Distinct().Count(), 3)}{(NativeFacts.Place(url.First().Url) is { } place ? $", at {NativeFacts.Code(place)}" : string.Empty)}");
                if (urls.Count > 40)
                    Line($"-{More(urls.Count, 40, "address", "addresses")}");
                Line();
            }
            if (doubtful > 0)
                Line($"{NativeFacts.Count(doubtful, "doubtful address", "doubtful addresses")} (short or incomplete) {(doubtful == 1 ? "is" : "are")} only in the knowledge files.\n");

            var any = false;
            var withTexts = _distinct
                .Select(b => (Binary: b, Texts: NativeFacts.NotableStrings(b).Where(t => !_quoted.Contains(t)).ToList()))
                .Where(x => x.Texts.Count > 0).ToList();
            foreach (var (binary, texts) in withTexts.Take(MaxDetailedBinaries))
            {
                if (!any)
                {
                    Line("**Observed** texts that functions refer to, such as messages. `%s` and `%d` stand for values that the program fills in.");
                    Line();
                }
                any = true;
                Line($"{Name(binary)}:");
                Line();
                foreach (var text in texts.Take(MaxTexts))
                    Line($"- {NativeFacts.Code(text, MaxTextLine)}");
                if (texts.Count > MaxTexts)
                    Line($"-{More(texts.Count, MaxTexts, "text")}");
                Line();
            }
            if (withTexts.Count > MaxDetailedBinaries)
                Line($"Texts of {NativeFacts.Count(withTexts.Count - MaxDetailedBinaries, "more file")} are in the knowledge files.\n");
            if (!any && urls.Count == 0)
                Line("None were found. Only web addresses and texts that a decompiled function refers to are recorded.\n");
        }

        private void Functions()
        {
            Line("## Notable functions");
            Line();
            var detailed = _distinct.Where(b => b.Functions.Count > 0).ToList();
            if (detailed.Count == 0 && _distinct.Count > 0 && _distinct.All(b => b.Kind != AppFileKind.Native))
            {
                Line("This section is about machine code, and none was analyzed.");
                Line();
                return;
            }
            if (detailed.Count == 0)
            {
                Line("No functions were recovered. [What is not known](#what-is-not-known) gives the reason for each file.");
                Line();
                return;
            }
            Line("**Derived** by a decompiler. The order puts the program's own functions first, then exported functions, functions with readable texts and long functions. It says nothing about importance to the user. A name like `sub_140001000` or `FUN_00401000` was made up from the address, because nothing names the function.");
            if (detailed.Any(b => OriginCounts.AreKnown(b.Functions)))
                Line("\nWhose code a function is, is **inferred**. **Own**: its source file is not one of the compiler or an SDK; it can still be of another library that was built in. **Library**: the compiler or an SDK brought it. **Unknown**: nothing shows which of the two it is.");
            Line();
            foreach (var binary in detailed.Take(MaxDetailedBinaries))
            {
                var exported = NativeFacts.ExportedNames(binary);
                var notable = NativeFacts.NotableFunctions(binary).Where(f => f.Origin != CodeOrigin.Library).OrderBy(f => f.Origin == CodeOrigin.Own ? 0 : 1).Take(MaxFunctions).ToList();
                Line($"### {Name(binary)}: {NativeFacts.FunctionCount(binary)}{OriginCounts.Describe(binary.Functions)}, {notable.Count} shown");
                Line();
                if (DebugFile(binary) is { } debugFile)
                    Line(debugFile + "\n");
                if (notable.Count > 0)
                    FunctionTable(notable, exported);
                var leftOut = new List<string>();
                if (binary.Functions.Count(f => f.Origin == CodeOrigin.Library) is > 0 and var library)
                    leftOut.Add(NativeFacts.Count(library, "library function"));
                if (leftOut.Count > 0 && binary.Functions.Count(f => f.IsThunk && f.Origin != CodeOrigin.Library) is > 0 and var stubs)
                    leftOut.Add($"{NativeFacts.Count(stubs, "other stub")}, which only {(stubs == 1 ? "jumps" : "jump")} to another function");
                if (leftOut.Count > 0)
                    Line($"Not in the table: {string.Join("; ", leftOut)}.\n");
            }
            if (detailed.Count > MaxDetailedBinaries)
                Line($"Functions of {NativeFacts.Count(detailed.Count - MaxDetailedBinaries, "more file")} are in the knowledge files.\n");
            Line("To read one function, run `prybar native function --project <name> --name <function or address>`.");
            Line();
        }

        private void FunctionTable(List<NativeFunction> functions, HashSet<string> exported)
        {
            // Only Ghidra knows these, and the source file only with a debug file.
            var signatures = functions.Exists(f => f.Signature is not null);
            var sources = functions.Exists(f => f.SourceFile is not null);
            Line($"| Function |{(signatures ? " Signature |" : string.Empty)}{(sources ? " Source file |" : string.Empty)} Address | Decompiled | Texts it refers to |");
            Line($"|---|{(signatures ? "---|" : string.Empty)}{(sources ? "---|" : string.Empty)}---|---|---|");
            foreach (var function in functions)
            {
                var texts = function.ReferencedStrings.Take(3).Select(t => NativeFacts.CodeInTable(t, 60));
                Line($"| {NativeFacts.CodeInTable(function.FullName ?? function.Name, 80)}{(exported.Contains(function.Name) ? " (exported)" : string.Empty)} |"
                    + (signatures ? $" {Optional(function.Signature, 160)} |" : string.Empty)
                    + (sources ? $" {Optional(function.SourceFile, 80)} |" : string.Empty)
                    + $" {NativeFacts.CodeInTable(function.EntryAddress)} | {NativeFacts.Prose(function.Status ?? (function.Pseudocode is null ? "no" : "yes"))} | {string.Join(", ", texts)}{(function.ReferencedStrings.Count > 3 ? ", ..." : string.Empty)} |");
            }
            Line();

            static string Optional(string? text, int maxLength) => text is null ? "not known" : NativeFacts.CodeInTable(text, maxLength);
        }

        /// <summary>What became of the debug file, which decides how much the names of the functions say. Null when that is not known.</summary>
        private static string? DebugFile(NativeBinaryInfo binary)
        {
            const string WithoutIt = "Without one, most names are made up, and little shows which functions are the program's own.";
            if (binary.DebugFile is not { } file)
                return null;
            var name = NativeFacts.Code(file.Name);
            return file.State switch
            {
                DebugFileState.Used => $"Names, types and source files are from the debug file {name}, which was made when the program was built.",
                DebugFileState.NotFound => $"The program names the debug file {name}, which was not found. Put it beside the program and run the analysis again{(NativeBinaryAnalyzer.FunctionEngine(binary) == "ghidra" || NativeBinaryAnalyzer.GhidraFailed(binary) ? string.Empty : " with `--engine ghidra`")}. {WithoutIt}",
                DebugFileState.Refused => $"The debug file {name} was not used: it belongs to another build or is damaged. {WithoutIt}",
                DebugFileState.NotUsed when NativeBinaryAnalyzer.OnlyGhidraCouldUseDebugFile(binary) && NativeBinaryAnalyzer.GhidraFailed(binary) => $"The debug file {name} was found, but not used, because Ghidra failed; see [What is not known](#what-is-not-known).",
                DebugFileState.NotUsed when NativeBinaryAnalyzer.OnlyGhidraCouldUseDebugFile(binary) => $"The debug file {name} was found, but only Ghidra can use it. Run the analysis with `--engine ghidra` to get its names.",
                DebugFileState.NotUsed => $"The debug file {name} was found, but not used; see [What is not known](#what-is-not-known).",
                _ => $"The program names no debug file that Prybar can look for. {WithoutIt}",
            };
        }

        // ------------------------------------------------------------------

        private void NotKnown()
        {
            Line("## What is not known");
            Line();
            Line("- Nothing was run, so this document cannot say what happens at run time: which functions are used, which files or servers are opened, and what a user sees.");
            var skipped = _app?.NotAnalyzed.Values.Sum() ?? 0;
            if (skipped > 0)
                Line($"- {skipped} of {NativeFacts.Count(_app!.TotalFiles, "file")} {(skipped == 1 ? "was" : "were")} not analyzed; see [Files](#files).");
            var shared = _distinct.Count < 2
                ? []
                : _distinct[0].Limitations.Where(l => _distinct.All(b => b.Limitations.Contains(l, StringComparer.Ordinal))).ToHashSet(StringComparer.Ordinal);
            foreach (var limitation in shared)
                Line($"- All analyzed files: {NativeFacts.Prose(limitation)}");
            foreach (var binary in _distinct)
            {
                var own = binary.Limitations.Where(l => !shared.Contains(l)).Select(l => NativeFacts.Prose(l.EndsWith('.') ? l : l + ".")).ToList();
                if (own.Count > 0)
                    Line($"- {Name(binary)}: {string.Join(" ", own)}");
            }
            Line();
            if (knowledge.OpenUnknowns.Count == 0)
                return;
            Line("Open questions:");
            Line();
            foreach (var unknown in knowledge.OpenUnknowns.Take(50))
                Line($"- {NativeFacts.Prose(unknown.Question.TrimEnd() is var q && q.EndsWith('?') || q.EndsWith('.') ? q : q + ".")}{(unknown.SuggestedAction is null ? string.Empty : $" Next step: {NativeFacts.Prose(unknown.SuggestedAction)}")}");
            if (knowledge.OpenUnknowns.Count > 50)
                Line($"-{More(knowledge.OpenUnknowns.Count, 50, "question")}");
            Line();
        }

        private void Method()
        {
            if (_binaries.Count == 0)
                return;
            Line("## How this was found");
            Line();
            Line("| File | Read by | SHA-256 |");
            Line("|---|---|---|");
            foreach (var binary in _binaries.Take(MaxFiles))
                Line($"| {NameInTable(binary)} | {NativeFacts.Prose(string.Join(", ", binary.Providers))} | `{NativeFacts.Prose(binary.Sha256)}` |");
            if (_binaries.Count > MaxFiles)
                Line($"\nThe table shows {MaxFiles} files.{More(_binaries.Count, MaxFiles, "file")}");
            var engines = _binaries.SelectMany(b => b.Evidence).Where(e => e.Provider is "zword" or "ghidra" || e is { Provider: "ilspycmd", Kind: EvidenceKind.Derivation })
                .Select(e => e.Location?.Split(',')[0]).Where(l => l is not null).Distinct(StringComparer.Ordinal).ToList();
            if (engines.Count > 0)
                Line($"\nDecompiler: {string.Join("; ", engines.Select(e => NativeFacts.Prose(e!)))}. The evidence for each finding is in `knowledge/native-binaries.json`.");
        }
    }
}
