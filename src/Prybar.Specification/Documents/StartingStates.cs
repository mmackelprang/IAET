using System.Text.RegularExpressions;

namespace Prybar.Specification.Documents;

/// <param name="Name">How the tests refer to it.</param>
/// <param name="Text">What the tests have in common before they start.</param>
/// <param name="Tests">The ids of these tests.</param>
internal sealed record StartingState(string Name, string Text, IReadOnlyList<string> Tests);

/// <summary>The states that several tests begin with, so that a tester reads each one once and sees what differs.</summary>
internal sealed partial class StartingStates
{
    private const int MinTests = 3;

    /// <summary>A shorter text is read faster than looked up.</summary>
    private const int MinLength = 40;

    private readonly Dictionary<string, StartingState> _byTest = new(StringComparer.Ordinal);

    public IReadOnlyList<StartingState> All { get; private init; } = [];

    public StartingState? Find(string test) => _byTest.GetValueOrDefault(test);

    /// <summary>What a test needs besides the state; empty when it needs nothing else.</summary>
    public static string RestOf(SpecEntry test, StartingState state) => Whole(test)[state.Text.Length..].TrimStart(' ');

    /// <summary>
    /// Finds the texts that three or more tests have in common: a whole <c>given</c>, or its first sentences. The text that
    /// saves the reader the most is taken first, and each test gets one state.
    /// </summary>
    public static StartingStates Of(IEnumerable<SpecEntry> tests)
    {
        var left = tests.Where(t => Whole(t).Length > 0).DistinctBy(t => t.Id, StringComparer.Ordinal).ToList();
        var order = left.Select((t, i) => (t.Id, i)).ToDictionary(t => t.Id, t => t.i, StringComparer.Ordinal);
        var found = new List<(string Text, List<SpecEntry> Tests)>();
        while (left.SelectMany(t => Beginnings(Whole(t)).Select(b => (Text: b, Test: t))).GroupBy(b => b.Text, b => b.Test, StringComparer.Ordinal)
            .Where(g => g.Key.Length >= MinLength && g.Count() >= MinTests).OrderByDescending(g => (g.Count() - 1) * g.Key.Length).ThenBy(g => g.Key, StringComparer.Ordinal).FirstOrDefault() is { } best)
        {
            found.Add((best.Key, [.. best]));
            left.RemoveAll(t => best.Contains(t));
        }

        var states = new StartingStates { All = [.. found.OrderBy(f => f.Tests.Min(t => order[t.Id])).Select((f, i) => new StartingState($"State {i + 1}", f.Text, [.. f.Tests.Select(t => t.Id)]))] };
        foreach (var state in states.All)
        {
            foreach (var test in state.Tests)
                states._byTest[test] = state;
        }
        return states;
    }

    /// <summary>Without the line breaks around it. Spaces can belong to a file that a tester has to make.</summary>
    private static string Whole(SpecEntry test) => string.IsNullOrWhiteSpace(test.Given) ? "" : test.Given.ReplaceLineEndings("\n").Trim('\n');

    /// <summary>The whole text, and what ends before each new sentence of its first line. Later lines can be those of a file, which is not divided, and neither is a quotation.</summary>
    private static IEnumerable<string> Beginnings(string text)
    {
        var line = text.IndexOf('\n', StringComparison.Ordinal) is var end and >= 0 ? text[..end] : text;
        return SentenceEnd().Matches(line).Select(m => text[..m.Index]).Where(IsClosed).Append(text);
    }

    /// <summary>Whether no quotation and no bracket is open at the end. A sign that is no quotation mark, as in 5", can say that one is; then the text is not divided there.</summary>
    private static bool IsClosed(string text) =>
        text.Count(c => c == '"') % 2 == 0 && text.Count(c => c == '`') % 2 == 0 && text.Count(c => c is '“' or '”' or '„') % 2 == 0 && text.Count(c => c is '«' or '»') % 2 == 0
        && SingleQuotes().Count(text) % 2 == 0 && text.Count(c => c is '(' or '[' or '{') == text.Count(c => c is ')' or ']' or '}');

    /// <summary>Not those inside a word, as in "don't".</summary>
    [GeneratedRegex(@"(?<![\p{L}\p{N}])['‘’‚‹›]|['‘’‚‹›](?![\p{L}\p{N}])", RegexOptions.CultureInvariant)]
    private static partial Regex SingleQuotes();

    /// <summary>The space between two sentences. Behind a single letter, as in "e.g.", and behind a usual abbreviation there is none.</summary>
    [GeneratedRegex(@"(?<!\b(?i:dr|mr|mrs|ms|prof|st|str|no|nr|vs|etc|inc|ltd|co|corp|dept|approx|fig|art|abs|bzw|usw|ca|inkl)\.)(?<=[\p{L}\p{N})""'”»]{2}[.!?])[ ]+(?=[\p{Lu}""'“„«(])", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceEnd();
}
