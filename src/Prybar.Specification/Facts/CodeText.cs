using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Prybar.Specification.Facts;

/// <summary>Reads a text that the code writes or puts together.</summary>
internal static class CodeText
{
    /// <summary>Stands for a part of a text that is only known when the program runs.</summary>
    public const string Part = "{…}";

    private const int MaxDepth = 20;

    /// <summary>A constant can be made of others, so that a few lines give a text without end.</summary>
    private const int MaxConstant = 10_000;

    /// <summary>The text of a literal, of parts joined with +, of an interpolated string or of <c>string.Format</c>, or a constant of the program; null for anything else.</summary>
    public static string? Read(SourceTypes types, ExpressionSyntax? expression) =>
        expression is null || expression.ContainsDiagnostics ? null : Read(types, expression, 0) is { } text && HasWords(text) ? text : null;

    /// <summary>The text of a format string with its places as parts; null when it is not valid.</summary>
    public static string? Format(string format)
    {
        var text = new StringBuilder();
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if (c is '{' or '}' && i + 1 < format.Length && format[i + 1] == c)
            {
                text.Append(c);
                i++;
            }
            else if (c == '{')
            {
                var end = format.IndexOf('}', i);
                if (end < 0 || !char.IsAsciiDigit(format[i + 1]) || format.AsSpan(i + 1, end - i - 1).Contains('{'))
                    return null;
                var digits = i + 1;
                while (char.IsAsciiDigit(format[digits]))
                    digits++;
                if (format[digits] is not ('}' or ',' or ':' or ' '))
                    return null;
                text.Append(Part);
                i = end;
            }
            else if (c == '}')
            {
                return null;
            }
            else
            {
                text.Append(c);
            }
        }
        return text.ToString();
    }

    /// <summary>What a method that takes a format string writes; the arguments start with that string.</summary>
    public static string? Formatted(SourceTypes types, SeparatedSyntaxList<ArgumentSyntax> arguments)
    {
        if (arguments.Count == 0 || arguments.Any(a => a.NameColon is not null))
            return null;
        if (arguments.Count == 1)
            return Read(types, arguments[0].Expression);
        return arguments[0].Expression.ContainsDiagnostics || arguments.Any(a => ChoosesText(a.Expression)) || Literal(arguments[0].Expression) is not { } format || Format(format) is not { } text || !HasWords(text) ? null : text;
    }

    public static ExpressionSyntax Bare(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax inner:
                    expression = inner.Expression;
                    break;
                case PostfixUnaryExpressionSyntax inner when inner.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                    expression = inner.Operand;
                    break;
                default:
                    return expression;
            }
        }
    }

    /// <summary>The text of a string literal; null for anything else.</summary>
    public static string? Literal(ExpressionSyntax expression) =>
        Bare(expression) is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression) ? literal.Token.ValueText : null;

    private static bool HasWords(string text) => text.Replace(Part, string.Empty, StringComparison.Ordinal).Any(c => !char.IsWhiteSpace(c));

    private static string? Read(SourceTypes types, ExpressionSyntax expression, int depth)
    {
        if (depth > MaxDepth)
            return null;
        expression = Bare(expression);
        return expression switch
        {
            LiteralExpressionSyntax => Literal(expression),
            InterpolatedStringExpressionSyntax interpolated => interpolated.Contents.OfType<InterpolationSyntax>().Any(i => ChoosesText(i.Expression)) ? null : string.Concat(interpolated.Contents.Select(c => c is InterpolatedStringTextSyntax text ? Unescape(text.TextToken.ValueText) : Part)),
            BinaryExpressionSyntax sum when sum.IsKind(SyntaxKind.AddExpression) => Join(types, sum, depth),
            InvocationExpressionSyntax call when IsFormat(call) => FormatCall(call.ArgumentList.Arguments),
            IdentifierNameSyntax or MemberAccessExpressionSyntax when types.ConstantOf(expression) is { } constant => types.TextOf(constant, () => Read(types, constant, depth + 1) is { Length: <= MaxConstant } text ? text : null),
            _ => null,
        };
    }

    /// <summary>
    /// Whether the code chooses between texts, as in <c>isNew ? "added" : "changed"</c>. In a message these words say
    /// something, so the message is not understood without them.
    /// </summary>
    private static bool ChoosesText(ExpressionSyntax expression) =>
        expression.DescendantNodesAndSelf().Where(n => n is ConditionalExpressionSyntax or SwitchExpressionSyntax || n.IsKind(SyntaxKind.CoalesceExpression))
            .Any(c => c.DescendantTokens().Any(t => t.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.InterpolatedStringTextToken && t.ValueText.Any(x => !char.IsWhiteSpace(x))));

    /// <summary>Roslyn leaves two braces, which stand for one, as they are.</summary>
    private static string Unescape(string text) => text.Replace("{{", "{", StringComparison.Ordinal).Replace("}}", "}", StringComparison.Ordinal);

    private static bool IsFormat(InvocationExpressionSyntax call) =>
        call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Format" } member
        && member.Expression is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.StringKeyword } or IdentifierNameSyntax { Identifier.ValueText: "String" };

    private static string? FormatCall(SeparatedSyntaxList<ArgumentSyntax> arguments)
    {
        // string.Format(CultureInfo.InvariantCulture, "...", ...)
        if (arguments.Count > 1 && Literal(arguments[0].Expression) is null && arguments[0].Expression.ToString().Contains("Culture", StringComparison.Ordinal))
            arguments = arguments.RemoveAt(0);
        return arguments.Count > 0 && arguments.All(a => a.NameColon is null && !ChoosesText(a.Expression)) && Literal(arguments[0].Expression) is { } format ? Format(format) : null;
    }

    private static string? Join(SourceTypes types, BinaryExpressionSyntax sum, int depth)
    {
        // Without recursion: a long text can have thousands of parts.
        var parts = new List<ExpressionSyntax>();
        ExpressionSyntax left = sum;
        while (left is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression))
        {
            parts.Add(binary.Right);
            left = binary.Left;
        }
        parts.Add(left);
        parts.Reverse();

        var texts = parts.ConvertAll(p => Read(types, p, depth + 1));
        if (parts.Where((p, i) => texts[i] is null).Any(ChoosesText))
            return null;
        var first = texts.FindIndex(t => t is not null);
        if (first < 0)
            return null;
        // What stands before the first text can be a sum of numbers, so it is one part.
        var result = new StringBuilder(first == 0 ? null : first == 1 ? OfChar(parts[0]) ?? Part : Part);
        for (var i = first; i < parts.Count; i++)
            result.Append(texts[i] ?? OfChar(parts[i]) ?? Part);
        return result.ToString();
    }

    private static string? OfChar(ExpressionSyntax expression) =>
        Bare(expression) is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.CharacterLiteralExpression) ? literal.Token.ValueText : null;
}
