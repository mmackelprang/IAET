using System.Text.RegularExpressions;

namespace Prybar.Core.Utilities;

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

    /// <summary>Stands for a known path until the pattern replaces it together with what follows.</summary>
    private const string Known = "C:/k";

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <param name="message">The message to clean.</param>
    /// <param name="known">
    /// Paths that can be in the message. They are found as exact text, so spaces and quotes in them do no harm. The home
    /// folder is always one of them.
    /// </param>
    public static string Hide(string message, params IEnumerable<string?> known)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(known);
        // The longest first, because one can be the beginning of another. A drive or "/" alone would match anything.
        foreach (var path in known.Append(Home).OfType<string>().Select(p => p.TrimEnd('/', '\\')).Where(p => p.Length > 3 && p.AsSpan().ContainsAny('/', '\\')).OrderByDescending(p => p.Length))
        {
            foreach (var form in new[] { path, path.Replace('\\', '/'), path.Replace('/', '\\'), path.Replace("\\", "\\\\", StringComparison.Ordinal) }.Distinct(StringComparer.Ordinal))
                message = message.Replace(form, Known, StringComparison.OrdinalIgnoreCase);
        }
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
