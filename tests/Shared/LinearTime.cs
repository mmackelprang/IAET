using System.Diagnostics;
using FluentAssertions;

namespace Prybar.Tests.Probes;

/// <summary>
/// Checks that work grows in step with the size of the text. A time limit alone also fails on a slow machine
/// that collects coverage, so work over the limit is compared with the same work on parts of the text.
/// </summary>
internal static class LinearTime
{
    /// <summary>The slow path works on a text of the size divided by this, as many times.</summary>
    public const int Parts = 8;

    private const int Length = 50_000;
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(250);

    /// <summary>Works on 50,000 characters of the repeated part.</summary>
    public static void Check(string part, Action<string> work) =>
        Check(count => string.Concat(Enumerable.Repeat(part, count)), Length / part.Length, work);

    /// <summary>Works on a text that is made for a size.</summary>
    public static void Check(Func<int, string> text, int size, Action<string> work)
    {
        var full = text(size);
        if (Measure(full, 1, work) < Fast)
            return;

        // The full text takes about as long as its 8 parts when time is linear, and 8 times as long when it is quadratic.
        // Both sides take similar time, so other work on the machine disturbs both, and it rarely does so 3 times in a row.
        var part = text(size / Parts);
        var ratios = new List<double>();
        do
            ratios.Add(Measure(full, 1, work) / Measure(part, Parts, work));
        while (ratios[^1] >= 3 && ratios.Count < 3);

        ratios[^1].Should().BeLessThan(3, "the full text must take about as long as its parts, but the rounds gave {0}", string.Join(", ", ratios));
    }

    private static TimeSpan Measure(string text, int times, Action<string> work)
    {
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < times; i++)
            work(text);
        return watch.Elapsed;
    }
}
