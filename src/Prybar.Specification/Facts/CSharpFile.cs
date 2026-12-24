using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Prybar.Specification.Facts;

/// <summary>One copy of a decompiled source file. Only its syntax is known: nothing is compiled, and no reference is read.</summary>
internal sealed record CSharpFile(EvidenceFile Evidence, SyntaxTree Tree)
{
    // An old program is also written in the newest syntax, so the version of the program says nothing here.
    private static readonly CSharpParseOptions Options = new(LanguageVersion.Latest, DocumentationMode.None);

    private readonly HashSet<int> _changed = [.. Evidence.ChangedLines];
    private readonly string[] _lines = Tree.GetText().ToString().Split('\n');
    private readonly int[] _starts = StartsOf(Tree.GetText().ToString());

    public static CSharpFile Parse(EvidenceFile evidence, string text)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(text);
        // A file that Roslyn cannot read safely is one that cannot be parsed.
        return SourceDepth.WithLargeStack(() => new CSharpFile(evidence, CSharpSyntaxTree.ParseText(SourceDepth.IsTooDeep(text) ? "}" : text, Options)));
    }

    public CompilationUnitSyntax Root => (CompilationUnitSyntax)Tree.GetRoot();

    /// <summary>Whether a part of the code is hidden or cannot be parsed, so that something can be missing from it.</summary>
    public bool HasGaps => Root.ContainsDiagnostics || _changed.Any(IsHidden);

    /// <summary>The number of the line, counted from 1. Roslyn also counts other line ends than LF, and the copies do not.</summary>
    public int LineOf(int position)
    {
        var index = Array.BinarySearch(_starts, position);
        return index >= 0 ? index + 1 : ~index;
    }

    public string LineText(int line) => _lines[line - 1].Trim();

    public bool IsChanged(TextSpan span) => _changed.Count > 0 && Lines(span).Any(_changed.Contains);

    /// <summary>Whether whole lines in this part were replaced, so that nobody knows what stood there.</summary>
    public bool HasHiddenLines(TextSpan span) => _changed.Count > 0 && Lines(span).Any(l => _changed.Contains(l) && IsHidden(l));

    private IEnumerable<int> Lines(TextSpan span)
    {
        var first = LineOf(span.Start);
        return Enumerable.Range(first, LineOf(span.End) - first + 1);
    }

    private bool IsHidden(int line) => line <= _lines.Length && LineText(line) is ['[', .., ']'] text && text.StartsWith("[" + FactList.Mark, StringComparison.Ordinal);

    private static int[] StartsOf(string text)
    {
        var starts = new List<int> { 0 };
        for (var at = text.IndexOf('\n', StringComparison.Ordinal); at >= 0; at = text.IndexOf('\n', at + 1))
            starts.Add(at + 1);
        return [.. starts];
    }
}
