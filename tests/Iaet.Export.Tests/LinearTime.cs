using System.Diagnostics;
using FluentAssertions;

namespace Iaet.Export.Tests;

/// <summary>
/// Checks that work grows in step with the size of the text. A time limit alone also fails on a slow
/// machine that collects coverage, so work over the limit is compared with the same work on a quarter of the text.
/// </summary>
internal static class LinearTime
{
    private const int Length = 200_000;
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(4);

    public static void Check(string part, Action<string> work)
    {
        var full = Measure(part, Length, work);
        if (full < Fast)
            return;

        // Four times the text takes about 4 times as long when time is linear, and 16 times when it is quadratic.
        var quarter = Shortest(part, Length / 4, work);
        full = Shortest(part, Length, work);
        (full / quarter).Should().BeLessThan(8, "{0} for the full text and {1} for a quarter of it must be linear", full, quarter);
    }

    private static TimeSpan Shortest(string part, int length, Action<string> work)
    {
        var first = Measure(part, length, work);
        var second = Measure(part, length, work);
        return first < second ? first : second;
    }

    private static TimeSpan Measure(string part, int length, Action<string> work)
    {
        var text = string.Concat(Enumerable.Repeat(part, length / part.Length));
        var watch = Stopwatch.StartNew();
        work(text);
        return watch.Elapsed;
    }
}
