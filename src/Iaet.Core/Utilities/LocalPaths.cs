using System.Text.RegularExpressions;

namespace Iaet.Core.Utilities;

/// <summary>
/// Takes file paths out of error messages before they are stored, because reports and prompts made from them are shared
/// and a path can hold the name of a user or project. The console shows the full message.
/// </summary>
public static partial class LocalPaths
{
    public const string Mark = "<local path>";

    // A folder name can hold spaces, so a path goes on to the last separator before a quote, colon or line end.
    [GeneratedRegex(@"(?:(?<![A-Za-z0-9])[A-Za-z]:[\\/]|(?<![\\\w])\\\\(?=\w)|(?<![\w.:/\\<~*-])~?/(?=[^\s/]+/))(?:[^'""`\r\n:]*[\\/])?[^\s'""`:,;)]*", RegexOptions.CultureInvariant, 2_000)]
    private static partial Regex PathPattern();

    public static string Hide(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        try
        {
            return PathPattern().Replace(message, m => Mark + (m.Value.EndsWith('.') ? "." : string.Empty));
        }
        catch (RegexMatchTimeoutException)
        {
            return Mark;
        }
    }
}
