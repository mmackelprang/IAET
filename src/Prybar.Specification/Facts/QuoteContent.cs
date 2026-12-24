using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Prybar.Specification.Facts;

/// <summary>
/// Whether a quote can prove anything. That <c>disposing)</c> or <c>"Limits": {</c> is in a file says nothing about the
/// program. A complete statement always counts, however common it is; what it means is for a person to judge.
/// </summary>
internal static partial class QuoteContent
{
    // ── Source ───────────────────────────────────────────────────────────────

    /// <param name="tokens">The tokens that the quote has at least a part of. Comments are none.</param>
    /// <param name="quote">The place of the quote, in the same text as the tokens.</param>
    public static bool Says(IReadOnlyList<SyntaxToken> tokens, TextSpan quote)
    {
        if (tokens.Count == 0 || tokens.All(t => t.Parent?.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null))
            return false;
        // The words of a message or an SQL statement, also when the rest of the statement is missing.
        if (tokens.Any(t => IsText(t) && Wording.HasTwoWords(PartOf(t, quote))))
            return true;
        if (tokens.Any(t => IsInStatement(t, quote)))
            return true;
        if (tokens.Count(t => IsName(t) || IsText(t) || t.IsKind(SyntaxKind.NumericLiteralToken) || t.IsKeyword()) < 2 || !IsBalanced(tokens))
            return false;
        var names = tokens.Where(IsName).Select(t => t.ValueText).Distinct(StringComparer.Ordinal).Count();
        return names > 2 || tokens.Index().Any(t => IsContent(t.Item, t.Index + 1 < tokens.Count ? tokens[t.Index + 1] : default, names));
    }

    /// <summary>Whether the quote holds a whole statement or declaration with this token, or a part of one that says something by itself.</summary>
    private static bool IsInStatement(SyntaxToken token, TextSpan quote)
    {
        for (var node = token.Parent; node is not null && quote.Contains(node.Span); node = node.Parent)
        {
            // A part that the parser had to add means that the copy is damaged here.
            if (IsWhole(node) && !node.GetLastToken(includeZeroWidth: true).IsMissing)
                return true;
        }
        return false;
    }

    private static bool IsWhole(SyntaxNode node) => node switch
    {
        BlockSyntax or EmptyStatementSyntax or BaseNamespaceDeclarationSyntax or IncompleteMemberSyntax => false,
        StatementSyntax or CatchClauseSyntax or SwitchLabelSyntax or SwitchExpressionArmSyntax => true,
        MemberDeclarationSyntax or AttributeListSyntax or BaseListSyntax or ConstructorInitializerSyntax => true,
        AssignmentExpressionSyntax => node.Parent is InitializerExpressionSyntax,
        ParameterSyntax => node.Parent?.Parent is TypeDeclarationSyntax, // Of a record, where it is a property.
        _ => false,
    };

    /// <summary>The same without a syntax tree: a statement is what ends as one.</summary>
    public static bool SaysAlone(IReadOnlyList<SyntaxToken> tokens, TextSpan quote) =>
        Says(tokens, quote) || tokens.Any(t => IsName(t) || t.IsKeyword()) && tokens[^1].IsKind(SyntaxKind.SemicolonToken) && !tokens[0].IsKind(SyntaxKind.UsingKeyword) && IsBalanced(tokens);

    private static bool IsContent(SyntaxToken token, SyntaxToken next, int names) => token.Kind() switch
    {
        SyntaxKind.NumericLiteralToken => token.Value is not 0,
        SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or SyntaxKind.InterpolatedStringTextToken => token.ValueText.Any(char.IsLetterOrDigit),
        // A name that is called, with another name or a value.
        SyntaxKind.IdentifierToken => next.IsKind(SyntaxKind.OpenParenToken) && names > 1,
        SyntaxKind.EqualsToken => next.IsKind(SyntaxKind.IdentifierToken) || token.Parent is AssignmentExpressionSyntax && next.Kind() is SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword,
        SyntaxKind.LessThanToken or SyntaxKind.GreaterThanToken => names > 0 && token.Parent is not (TypeArgumentListSyntax or TypeParameterListSyntax),
        SyntaxKind.EqualsEqualsToken or SyntaxKind.ExclamationEqualsToken or SyntaxKind.LessThanEqualsToken or SyntaxKind.GreaterThanEqualsToken
            or SyntaxKind.AmpersandAmpersandToken or SyntaxKind.BarBarToken or SyntaxKind.QuestionQuestionToken or SyntaxKind.QuestionQuestionEqualsToken or SyntaxKind.EqualsGreaterThanToken
            or SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.AsteriskToken or SyntaxKind.SlashToken or SyntaxKind.PercentToken or SyntaxKind.ExclamationToken
            or SyntaxKind.AmpersandToken or SyntaxKind.BarToken or SyntaxKind.CaretToken
            or SyntaxKind.PlusEqualsToken or SyntaxKind.MinusEqualsToken or SyntaxKind.AsteriskEqualsToken or SyntaxKind.SlashEqualsToken => names > 0,
        SyntaxKind.IfKeyword or SyntaxKind.WhileKeyword or SyntaxKind.SwitchKeyword or SyntaxKind.CaseKeyword or SyntaxKind.CatchKeyword or SyntaxKind.ThrowKeyword or SyntaxKind.NewKeyword
            or SyntaxKind.IsKeyword or SyntaxKind.AsKeyword or SyntaxKind.ForEachKeyword or SyntaxKind.LockKeyword or SyntaxKind.UsingKeyword or SyntaxKind.TypeOfKeyword => names > 0,
        // The declaration of a type or member.
        SyntaxKind.ClassKeyword or SyntaxKind.StructKeyword or SyntaxKind.InterfaceKeyword or SyntaxKind.EnumKeyword or SyntaxKind.RecordKeyword or SyntaxKind.DelegateKeyword or SyntaxKind.GetKeyword or SyntaxKind.SetKeyword or SyntaxKind.PublicKeyword or SyntaxKind.PrivateKeyword or SyntaxKind.ProtectedKeyword or SyntaxKind.InternalKeyword
            or SyntaxKind.StaticKeyword or SyntaxKind.ConstKeyword or SyntaxKind.OverrideKeyword or SyntaxKind.EventKeyword => names > 0,
        _ => false,
    };

    private static bool IsName(SyntaxToken token) => token.IsKind(SyntaxKind.IdentifierToken);

    private static bool IsText(SyntaxToken token) => token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.Utf8StringLiteralToken or SyntaxKind.InterpolatedStringTextToken
        or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken
        or SyntaxKind.CharacterLiteralToken;

    private static string PartOf(SyntaxToken token, TextSpan quote)
    {
        var part = token.Span.Intersection(quote) ?? default;
        return token.Text.Substring(part.Start - token.SpanStart, part.Length);
    }

    /// <summary>A quote such as <c>disposing)</c> is a piece of a statement. A block can go on after the quote.</summary>
    private static bool IsBalanced(IReadOnlyList<SyntaxToken> tokens)
    {
        var (round, square) = (0, 0);
        foreach (var token in tokens)
        {
            round += token.Kind() switch { SyntaxKind.OpenParenToken => 1, SyntaxKind.CloseParenToken => -1, _ => 0 };
            square += token.Kind() switch { SyntaxKind.OpenBracketToken => 1, SyntaxKind.CloseBracketToken => -1, _ => 0 };
            if (round < 0 || square < 0)
                return false;
        }
        return round == 0 && square == 0;
    }

    // ── Settings and metadata ────────────────────────────────────────────────

    /// <summary>Whether a quote of a file that is no source holds a name with its value.</summary>
    /// <param name="file">The name of the copy.</param>
    /// <param name="quote">The quote, with spaces for comments.</param>
    /// <param name="lines">The whole lines that it is in.</param>
    public static bool HasValue(string file, string quote, IEnumerable<string> lines)
    {
        if (!file.StartsWith(EvidenceCopies.SettingsCopies, StringComparison.Ordinal))
        {
            // Here a version or a list of names belongs to its line, so half a line can say something else.
            var quoted = quote.Split('\n').Select(l => l.Trim()).ToHashSet(StringComparer.Ordinal);
            return lines.Any(l => quoted.Contains(l.Trim()) && l.IndexOf(": ", StringComparison.Ordinal) is > 0 and var at && l.AsSpan(at + 1).Trim().Length > 0);
        }
        return IsJson(file) ? JsonValue().IsMatch(quote)
            : XmlAttribute().Matches(quote).Any(m => m.Groups[1].Value is not ("key" or "name" or "serializeAs" or "xmlns")) || XmlText().IsMatch(quote) || XmlEmpty().IsMatch(quote);
    }

    /// <summary>Replaces the comments of a settings file by spaces, so that every other character keeps its place.</summary>
    public static string WithoutComments(string file, string text) => !file.StartsWith(EvidenceCopies.SettingsCopies, StringComparison.Ordinal) ? text
        : (IsJson(file) ? JsonComment() : XmlComment()).Replace(text, m => m.Value[0] == '"' ? m.Value : new string(' ', m.Length));

    private static bool IsJson(string file) => file.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    // The value is complete, empty, or the first one of a list.
    [GeneratedRegex("""
        "(?:[^"\\]|\\.)*"\s*:\s*(?:\[\s*\]|\{\s*\}|(?:\[\s*)?(?:"(?:[^"\\]|\\.)*"|[^\s"{}\[\],]))
        """, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex JsonValue();

    // A text is matched too, because it can hold "//".
    [GeneratedRegex("""
        "(?>(?:[^"\\]|\\.)*)"|//[^\n]*|/\*(?>(?:[^*]|\*(?!/))*)(?:\*/)?
        """, RegexOptions.CultureInvariant)]
    private static partial Regex JsonComment();

    [GeneratedRegex("<!--.*?(?:-->|\\z)", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex XmlComment();

    [GeneratedRegex("""
        (?<![\w:.-])([\w:.-]+)\s*=\s*(?:"[^"]*"|'[^']*')
        """, RegexOptions.CultureInvariant)]
    private static partial Regex XmlAttribute();

    // An "add" or "setting" without a value is only a key.
    [GeneratedRegex(@"<(?!(?:add|setting)\b)([\w:.-]+)(?:\s[^<>]*)?(?:/>|>\s*</\1\s*>)", RegexOptions.CultureInvariant)]
    private static partial Regex XmlEmpty();

    [GeneratedRegex(">\\s*[^<>\\s]", RegexOptions.CultureInvariant)]
    private static partial Regex XmlText();
}
