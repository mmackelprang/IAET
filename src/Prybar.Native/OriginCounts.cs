using Prybar.Core.Models;

namespace Prybar.Native;

/// <summary>Says how many functions are the program's own code, for output to a person.</summary>
public static class OriginCounts
{
    /// <summary>
    /// False when nothing tells for any function where it is from: zword does not say, and knowledge of an older Prybar has
    /// no such field. "0 own" would then read like a result.
    /// </summary>
    public static bool AreKnown(IReadOnlyCollection<NativeFunction> functions)
    {
        ArgumentNullException.ThrowIfNull(functions);
        return functions.Any(f => f.Origin != CodeOrigin.Unknown);
    }

    /// <summary><c> (9 own, 80 library, 31 unknown)</c>, to stand behind the number of functions; empty when nothing is known.</summary>
    public static string Describe(IReadOnlyCollection<NativeFunction> functions) => !AreKnown(functions) ? string.Empty
        : $" ({functions.Count(f => f.Origin == CodeOrigin.Own)} own, {functions.Count(f => f.Origin == CodeOrigin.Library)} library, {functions.Count(f => f.Origin == CodeOrigin.Unknown)} unknown)";
}
