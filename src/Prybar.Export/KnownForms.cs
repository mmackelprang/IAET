using System.Text.RegularExpressions;
using Prybar.Export.Generators;

namespace Prybar.Export;

/// <summary>Credentials that are known by their form alone. Some forms need the text around them, so the whole text or URL is searched.</summary>
internal static partial class KnownForms
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

    public static string Replace(string text, string mark)
    {
        if (text.Length < 12)
            return text;
        text = PrivateKey().Replace(text, m => string.IsNullOrWhiteSpace(m.Groups["value"].Value)
            ? m.Value
            : string.Concat(m.ValueSpan[..(m.Groups["value"].Index - m.Index)], SecretRedactor.MarkLines(m.Groups["value"].ValueSpan, mark), m.Groups["end"].ValueSpan));
        text = Token().Replace(text, mark);
        return PossibleToken().Replace(text, m => m.Value.EndsWith('=') || (m.Value.Any(char.IsDigit) && m.Value.Any(char.IsLetter)) ? mark : m.Value);
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]{0,40}PRIVATE KEY(?: BLOCK)?-----(?<value>[\s\S]*?)(?<end>-----END [A-Z0-9 ]{0,40}PRIVATE KEY(?: BLOCK)?-----|\z)", Options)]
    private static partial Regex PrivateKey();

    [GeneratedRegex("""
        (?<=hooks\.slack\.com/(?:services|workflows|triggers)/)[A-Za-z0-9/_-]{8,}
        | (?<=discord(?:app)?\.com/api/webhooks/[0-9]{1,30}/)[A-Za-z0-9_-]{8,}
        | (?<=/bot)[0-9]{6,12}:[A-Za-z0-9_-]{30,}
        | (?<![A-Za-z0-9])(?:AKIA|ASIA)[0-9A-Z]{16}
        | (?<![A-Za-z0-9])gh[pousr]_[A-Za-z0-9]{16,}
        | (?<![A-Za-z0-9])github_pat_[A-Za-z0-9_]{16,}
        | (?<![A-Za-z0-9])npm_[A-Za-z0-9]{30,}
        | (?<![A-Za-z0-9])SG\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}
        | (?<![A-Za-z0-9])glpat-[A-Za-z0-9_-]{16,}
        | (?<![A-Za-z0-9])AIza[A-Za-z0-9_-]{20,}
        | (?<![A-Za-z0-9])ya29\.[A-Za-z0-9_-]{10,}
        | (?<![A-Za-z0-9/])1//0[A-Za-z0-9_-]{20,}
        | (?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}(?:\.[A-Za-z0-9_-]*)?
        | (?<![A-Za-z0-9])xox[a-z]-[A-Za-z0-9-]{10,}
        | (?<![A-Za-z0-9])[rs]k_(?:live|test)_[A-Za-z0-9]{10,}
        | (?<=\bBearer[ ])[A-Za-z0-9\-._~+/]{16,}=*
        | (?<=\binline:)[A-Za-z0-9+/=]{20,}
        | (?<![A-Za-z0-9])MII[A-Za-z0-9+/]{40,}={0,2}
        """, Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Token();

    // These beginnings also occur in ordinary text, so the rest has to look generated.
    [GeneratedRegex(@"(?<![A-Za-z0-9])sk-(?!ssh-|ecdsa-)[A-Za-z0-9_-]{16,}|(?<=\bBasic )[A-Za-z0-9+/]{8,}={0,2}", Options)]
    private static partial Regex PossibleToken();
}
