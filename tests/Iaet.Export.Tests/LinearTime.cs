using System.Diagnostics;
using FluentAssertions;

namespace Iaet.Export.Tests;

/// <summary>
/// Checks that work grows in step with the size of the text. A time limit alone also fails on a slow
/// machine that collects coverage, so work over the limit is compared with the same work on a quarter of the text.
/// </summary>
internal static class LinearTime
{
    private const int Length = 50_000;
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(250);

    /// <summary>Works on 50,000 characters of the repeated part.</summary>
    public static void Check(string part, Action<string> work) =>
        Check(count => string.Concat(Enumerable.Repeat(part, count)), Length / part.Length, work);

    /// <summary>Works on a text that is made for a size.</summary>
    public static void Check(Func<int, string> text, int size, Action<string> work)
    {
        var fullText = text(size);
        if (Measure(fullText, work) < Fast)
            return;

        // Four times the text takes about 4 times as long when time is linear, and 16 times when it is quadratic.
        var quarter = Shortest(text(size / 4), work);
        var full = Shortest(fullText, work);
        (full / quarter).Should().BeLessThan(8, "{0} for the full text and {1} for a quarter of it must be linear", full, quarter);
    }

    private static TimeSpan Shortest(string text, Action<string> work) =>
        Enumerable.Range(0, 3).Min(_ => Measure(text, work));

    private static TimeSpan Measure(string text, Action<string> work)
    {
        var watch = Stopwatch.StartNew();
        work(text);
        return watch.Elapsed;
    }
}
