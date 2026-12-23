using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Iaet.Export.Generators;

namespace Iaet.Export;

public sealed partial class TrafficRedactor
{
    private static readonly JsonReaderOptions Reading = new()
    {
        AllowMultipleValues = true, // One value per line, or in parts with their lengths in between, as Google sends them.
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = 512,
    };

    private static readonly SearchValues<char> PrefixCharacters = SearchValues.Create(")]}'&,;:()0123456789 \r\nwhilefor/");

    private readonly record struct Edit(int Start, int Length, string Text);

    /// <summary>An object or array that the reader is in.</summary>
    /// <param name="IsArray">Whether it is an array.</param>
    /// <param name="Kind">What the name that it belongs to says about the values in it.</param>
    /// <param name="FieldName">The name that it belongs to.</param>
    private sealed record Container(bool IsArray, NameKind Kind, string FieldName)
    {
        public string Property { get; set; } = "";

        /// <summary>In <c>{"name": "password", "value": "x"}</c>, the kind of "password".</summary>
        public NameKind PairKind { get; set; }

        /// <summary>A value that was read before the name that it belongs to.</summary>
        public (int Start, int Length, string Value, bool IsNumber)? Unnamed { get; set; }
    }

    /// <summary>
    /// Redacts JSON, also after a prefix such as <c>)]}'</c>. Only the hidden values change, and the rest stays as it was
    /// sent. When the text ends too early or has a mistake, the part after it is redacted as text, and hidden as a whole
    /// when it belongs to a secret.
    /// </summary>
    /// <returns>The redacted text, or null when it is not JSON.</returns>
    private string? RedactJson(string text)
    {
        var start = JsonStart(text);
        if (start < 0)
            return null;

        var bytes = Encoding.UTF8.GetBytes(text[start..]);
        var edits = new List<Edit>();
        var containers = new Stack<Container>();
        var reader = new Utf8JsonReader(bytes, Reading);
        var read = 0;
        var complete = true;
        try
        {
            while (reader.Read())
            {
                RedactToken(ref reader, containers, edits);
                read = (int)reader.BytesConsumed;
            }
        }
        catch (JsonException)
        {
            complete = false;
        }

        // "[info] text" is not JSON, and neither is a word in quotes with more text behind it.
        if (!complete && containers.Count == 0 && edits.Count == 0)
            return null;

        var result = new StringBuilder(text.Length).Append(text, 0, start);
        var copied = 0;
        foreach (var edit in edits.OrderBy(e => e.Start))
        {
            result.Append(Encoding.UTF8.GetString(bytes, copied, edit.Start - copied)).Append(edit.Text);
            copied = edit.Start + edit.Length;
        }
        result.Append(Encoding.UTF8.GetString(bytes, copied, read - copied));
        if (complete)
            return result.Append(Encoding.UTF8.GetString(bytes, read, bytes.Length - read)).ToString();

        var rest = Encoding.UTF8.GetString(bytes, read, bytes.Length - read);
        return result.Append(IsInSecret(containers) ? " \"REDACTED: the rest could not be read\"" : RedactText(rest)).ToString();
    }

    private static int JsonStart(string text)
    {
        var start = text.AsSpan().IndexOfAnyExcept("\uFEFF \t\r\n");
        if (start < 0)
            return -1;
        if (text[start] is '{' or '[' or '"')
            return start;
        // )]}'  while(1);  for(;;);  and the number in front of a Socket.IO message
        var json = text.AsSpan(start, Math.Min(32, text.Length - start)).IndexOfAny('{', '[');
        return json > 0 && text.AsSpan(start, json).IndexOfAnyExcept(PrefixCharacters) < 0 ? start + json : -1;
    }

    private static bool IsInSecret(Stack<Container> containers) =>
        containers.TryPeek(out var container)
        && (KindOf(container) is NameKind.Secret or NameKind.Cookie || (IsValue(container) && container.PairKind is not NameKind.Ordinary));

    private void RedactToken(ref Utf8JsonReader reader, Stack<Container> containers, List<Edit> edits)
    {
        var container = containers.TryPeek(out var top) ? top : null;
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject or JsonTokenType.StartArray:
                var kind = container is null ? NameKind.Ordinary : KindOf(container);
                if (container is not null && IsValue(container) && kind == NameKind.Ordinary)
                    kind = container.PairKind;
                containers.Push(new Container(reader.TokenType == JsonTokenType.StartArray, kind, NameOf(container)));
                break;

            case JsonTokenType.EndObject or JsonTokenType.EndArray:
                containers.Pop();
                break;

            case JsonTokenType.PropertyName:
                var name = Text(ref reader);
                container!.Property = name;
                if (RedactName(name) is var redactedName && redactedName != name)
                    edits.Add(Replace(ref reader, Quote(redactedName)));
                break;

            case JsonTokenType.String:
                RedactString(ref reader, container, edits);
                break;

            case JsonTokenType.Number:
                var number = Encoding.UTF8.GetString(reader.ValueSpan);
                if (IsHiddenNumber(container, number))
                    edits.Add(Replace(ref reader, "0"));
                else if (container is not null && IsUnnamed(container))
                    container.Unnamed = (Start(ref reader), reader.ValueSpan.Length, number, true);
                break;
        }
    }

    private void RedactString(ref Utf8JsonReader reader, Container? container, List<Edit> edits)
    {
        var value = Text(ref reader);
        if (container is not null)
        {
            if (IsSecretString(container, value))
            {
                if (value != Mark)
                    edits.Add(Replace(ref reader, Quote(Hide(value, Mark))));
                return;
            }
            if (!container.IsArray && SecretNames.IsNameField(container.Property))
                NameValue(container, SecretNames.Of(value, isParameter: true), edits);
        }

        var redacted = container?.Property.Equals("pseudocode", StringComparison.OrdinalIgnoreCase) == true ? RedactCode(value) : RedactValue(value);
        if (redacted != value)
            edits.Add(Replace(ref reader, Quote(redacted)));
        else if (container is not null && IsUnnamed(container))
            container.Unnamed = (Start(ref reader), reader.ValueSpan.Length + 2, value, false);
    }

    private static bool IsSecretString(Container container, string value)
    {
        if (IsValue(container) && container.PairKind != NameKind.Ordinary)
        {
            if (container.PairKind == NameKind.Cookie ? !IsEmptyOrHidden(value) : IsSecretValue(container.PairKind, value))
                return true;
        }
        // {"cookies": {"SID": "x"}} holds values, and {"cookies": ["SID"]} holds names.
        if (container is { IsArray: false, Kind: NameKind.Cookie } && KindOf(container) == NameKind.Cookie)
            return !SecretNames.IsNameField(container.Property) && !IsEmptyOrHidden(value);
        return IsSecretValue(KindOf(container), value);
    }

    private bool IsHiddenNumber(Container? container, string number)
    {
        if (ReplaceKnown(number, _ => Mark) == Mark)
            return true;
        if (container is null || SecretNames.IsPlural(NameOf(container)))
            return false;
        return KindOf(container) == NameKind.Secret || (IsValue(container) && container.PairKind is NameKind.Secret or NameKind.Cookie);
    }

    /// <summary>What is known about the next value of a container: by its own name, or else by the names around it.</summary>
    private static NameKind KindOf(Container container)
    {
        if (container.IsArray)
            return container.Kind;
        var own = SecretNames.Of(container.Property);
        return container.Kind is NameKind.Secret or NameKind.Cookie && own != NameKind.Secret && !SecretNames.IsDescription(container.Property)
            ? container.Kind
            : own;
    }

    private static string NameOf(Container? container) =>
        container is null ? "" : container.IsArray ? container.FieldName : container.Property;

    private static bool IsValue(Container container) => !container.IsArray && SecretNames.IsValueField(container.Property);

    private static bool IsUnnamed(Container container) => IsValue(container) && container.PairKind == NameKind.Ordinary;

    private void NameValue(Container container, NameKind kind, List<Edit> edits)
    {
        if (kind == NameKind.Ordinary)
            return;
        container.PairKind = kind;
        if (container.Unnamed is not var (start, length, value, isNumber))
            return;
        container.Unnamed = null;
        if (isNumber ? kind is NameKind.Secret or NameKind.Cookie : IsSecretValue(kind, value) || (kind == NameKind.Cookie && !IsEmptyOrHidden(value)))
            edits.Add(new Edit(start, length, isNumber ? "0" : Quote(Hide(value, Mark))));
    }

    /// <summary>The text of a string. One with half of a surrogate pair cannot be decoded, and is taken as it is written.</summary>
    private static string Text(ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString()!;
        }
        catch (InvalidOperationException)
        {
            return Encoding.UTF8.GetString(reader.ValueSpan);
        }
    }

    private static int Start(ref Utf8JsonReader reader) => (int)reader.TokenStartIndex;

    private static Edit Replace(ref Utf8JsonReader reader, string text) =>
        new(Start(ref reader), reader.ValueSpan.Length + (reader.TokenType == JsonTokenType.Number ? 0 : 2), text);

    private static string Quote(string value) => $"\"{JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\"";
}
