using System.Text.RegularExpressions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Export;
using Prybar.Native;
using Prybar.Native.DotNet;

namespace Prybar.Specification;

/// <summary>
/// Finds assemblies that still belong to the program but have no C# source any more. Their facts did not change, and
/// their ids would be lost for good.
/// </summary>
internal static partial class LostSource
{
    private const string NotMade = "ilspycmd was missing or failed when it was analyzed";

    /// <exception cref="InvalidDataException">There is such an assembly.</exception>
    public static void Refuse(AppSpec earlier, IReadOnlyList<EvidenceFile> files, NativeKnowledge knowledge, TrafficRedactor redactor, string unchanged)
    {
        var now = files.Select(f => FolderOf(f.File)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lost = earlier.Facts.Select(f => FolderOf(f.File)).Where(f => f is not null && !now.Contains(f)).GroupBy(f => f!, StringComparer.OrdinalIgnoreCase).ToList();
        if (lost.Count == 0)
            return;

        var known = AssembliesOf(knowledge).GroupBy(a => redactor.RedactFound("name", a.Name).TrimEnd('.', ' '), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(a => a.Reason).FirstOrDefault(r => r is not null) ?? NotMade, StringComparer.OrdinalIgnoreCase);
        var reasons = new List<string>();
        foreach (var folder in lost)
        {
            // Two assemblies with one name have a number at the end. One that the program does not have any more is gone, which is right.
            if (known.TryGetValue(folder.Key, out var reason) || known.TryGetValue(Number().Replace(folder.Key, ""), out reason))
                reasons.Add($"{folder.Key} ({folder.Count()} {(folder.Count() == 1 ? "fact" : "facts")}): {redactor.RedactFound("note", reason).TrimEnd('.')}.");
        }
        if (reasons.Count > 0)
        {
            throw new InvalidDataException(TerminalText.Escape($"spec/spec.json has facts from C# source that the project does not have any more, and they would be gone with their ids. {string.Join(" ", reasons)} ")
                + $"The source is made by ilspycmd. {IlspyLocator.InstallHint}. Then run `prybar native analyze --program` and this command again, or add --accept-missing to go on without these facts. {unchanged}");
        }
    }

    private static string? FolderOf(string file) => file.StartsWith(EvidenceCopies.SourceCopies, StringComparison.Ordinal) && file.Split('/') is [_, var folder, _, ..] ? folder : null;

    /// <summary>Everything that belongs to the program, with the reason why it has no source, as far as it is known.</summary>
    private static IEnumerable<(string Name, string? Reason)> AssembliesOf(NativeKnowledge knowledge)
    {
        var own = knowledge.Binaries.Where(b => !knowledge.IsOutsideApp(b)).ToList();
        foreach (var binary in own)
        {
            yield return (Path.GetFileNameWithoutExtension(binary.Path), binary.Limitations.FirstOrDefault(l => l.StartsWith(DotNetAnalyzer.NoSource, StringComparison.Ordinal)));
            foreach (var packed in binary.Assemblies)
                yield return (packed.Name, binary.Limitations.FirstOrDefault(l => l.StartsWith(packed.Name + ".dll: ", StringComparison.Ordinal) || l.StartsWith(packed.Name + ".exe: ", StringComparison.Ordinal)));
            foreach (var unread in binary.UnreadLibraries)
                yield return (Path.GetFileNameWithoutExtension(unread), $"it is packed inside {Path.GetFileName(binary.Path)} and was not read");
        }
        foreach (var file in knowledge.Inventory?.Files.Where(f => f.AnalyzedAs is null && f.Kind is AppFileKind.DotNet or AppFileKind.Unreadable) ?? [])
            yield return (Path.GetFileNameWithoutExtension(file.Path), file.NotAnalyzedReason);
        foreach (var reference in own.SelectMany(b => b.Assemblies).SelectMany(a => a.References).Where(r => !r.IsDotNet))
            yield return (reference.Name, "the program refers to it, and no file that fits was analyzed");
    }

    [GeneratedRegex("-[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex Number();
}
