using Prybar.Specification.Facts;

namespace Prybar.Specification.Tests;

/// <summary>Source for the extractors: the invented program in Samples/ShopFill, and small pieces.</summary>
internal static class SourceSamples
{
    public const string Sha = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    /// <param name="edit">Changes the text of a file, for its name.</param>
    /// <param name="changed">The lines that a file says are changed, for its name.</param>
    public static IReadOnlyList<CSharpFile> ShopFill(Func<string, string, string>? edit = null, Func<string, string, IReadOnlyList<int>>? changed = null) =>
        [.. Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Samples", "ShopFill"), "*.cs").Order(StringComparer.Ordinal).Select(path =>
        {
            var name = Path.GetFileName(path);
            var text = File.ReadAllText(path).ReplaceLineEndings("\n");
            text = edit?.Invoke(name, text) ?? text;
            return Parse(text, name, changed?.Invoke(name, text) ?? []);
        })];

    public static CSharpFile Parse(string text, string name = "A.cs", IReadOnlyList<int>? changed = null, string assembly = "ShopFill")
    {
        ArgumentNullException.ThrowIfNull(text);
        return CSharpFile.Parse(new EvidenceFile($"source/{assembly}/{name}", assembly, "original", "copy", Sha, changed ?? []), text.ReplaceLineEndings("\n"));
    }

    /// <summary>The number of the first line with this text.</summary>
    public static int LineWith(string text, string part) => Array.FindIndex(text.Split('\n'), l => l.Contains(part, StringComparison.Ordinal)) + 1;

    public static IEnumerable<(string Subject, string Value)> Of(this FoundFacts found, FactKind kind) => found.Facts.Where(f => f.Kind == kind).Select(f => (f.Subject, f.Value));
}
