using Microsoft.CodeAnalysis.Text;
using Prybar.Core.Models;

namespace Prybar.Specification.Facts;

/// <summary>
/// Collects facts, and leaves out those that rest on a hidden value. The same fact at several places is in the list once for
/// each: <see cref="FactMerger"/> makes one of them.
/// </summary>
internal sealed class FactList
{
    /// <summary>In every text with which the redactor replaces a credential.</summary>
    public const string Mark = "REDACTED";

    private readonly List<SpecFact> _facts = [];
    private readonly Dictionary<string, int> _leftOut = new(StringComparer.Ordinal);
    private readonly List<string> _notes = [];
    private readonly Dictionary<(string File, string What), SortedSet<int>> _lines = [];

    public void Note(string note)
    {
        if (!_notes.Contains(note))
            _notes.Add(note);
    }

    /// <summary>One note for all lines of a file with the same problem.</summary>
    public void NoteLine(CSharpFile file, string what, int position) => NoteLine(file.Evidence, what, file.LineOf(position));

    public void NoteLine(EvidenceFile file, string what, int line)
    {
        if (!_lines.TryGetValue((file.File, what), out var lines))
            _lines[(file.File, what)] = lines = [];
        lines.Add(line);
    }

    /// <summary>Counts a fact that rests on a hidden value.</summary>
    public void LeaveOut(EvidenceFile file) => _leftOut[file.File] = _leftOut.GetValueOrDefault(file.File) + 1;

    public void NoteDamage(IReadOnlyList<CSharpFile> files)
    {
        foreach (var file in files.Where(f => f.Root.ContainsDiagnostics))
            Note($"{file.Evidence.File}: a part of it cannot be parsed, so facts can be missing.");
    }

    /// <param name="file">The file with the code.</param>
    /// <param name="kind">What was found.</param>
    /// <param name="subject">The type and member, or a name.</param>
    /// <param name="value">What is known about it.</param>
    /// <param name="span">All code that the value was read from; the quote is its first line.</param>
    /// <param name="limitations">What the fact does not say.</param>
    public void Add(CSharpFile file, FactKind kind, string subject, string value, TextSpan span, params IReadOnlyList<string> limitations)
    {
        if (file.IsChanged(span) || HasMark(subject) || HasMark(value))
            LeaveOut(file.Evidence);
        else
            AddKnown(file, kind, subject, value, span, limitations);
    }

    /// <param name="file">The file with the code.</param>
    /// <param name="subject">The type and member.</param>
    /// <param name="text">The text that is shown.</param>
    /// <param name="span">The call.</param>
    /// <param name="endsLine">Whether the call ends the line after the text; null when that does not apply.</param>
    public void AddMessage(CSharpFile file, string subject, string text, TextSpan span, bool? endsLine)
    {
        var count = _facts.Count;
        Add(file, FactKind.Message, subject, text, span);
        if (_facts.Count > count)
            _facts[^1] = _facts[^1] with { EndsLine = endsLine };
    }

    /// <summary>For a value from several places, which the caller has checked.</summary>
    public void AddKnown(CSharpFile file, FactKind kind, string subject, string value, TextSpan span, IReadOnlyList<string> limitations)
    {
        var line = file.LineOf(span.Start);
        AddKnown(file.Evidence, kind, subject, value, line, file.LineText(line), EvidenceKind.Derivation, limitations);
    }

    /// <summary>For a file that is not C# source. The caller has checked for hidden values.</summary>
    public void AddKnown(EvidenceFile file, FactKind kind, string subject, string value, int line, string quote, EvidenceKind evidence, IReadOnlyList<string> limitations)
    {
        _facts.Add(new SpecFact
        {
            Kind = kind,
            Subject = subject,
            Value = value,
            Quote = quote,
            File = file.File,
            Line = line,
            Sha256 = file.BinarySha256,
            Evidence = evidence,
            Limitations = limitations,
        });
    }

    public static bool HasMark(string text) => text.Contains(Mark, StringComparison.Ordinal);

    public FoundFacts ToFacts() => new(_facts, [.. _notes, .. _lines.Select(l => $"{l.Key.File}: {l.Key.What} (line {string.Join(", ", l.Value)})."), .. _leftOut.Select(f => f.Value == 1
        ? $"{f.Key}: 1 fact was left out, because a value in its lines is hidden."
        : $"{f.Key}: {f.Value} facts were left out, because a value in their lines is hidden.")]);
}
