using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Prybar.Export.Generators;

namespace Prybar.Export;

public sealed partial class TrafficRedactor
{
    private static readonly JsonReaderOptions Reading = new()
    {
        AllowMultipleValues = true, // One value per line, or in parts with their lengths in between, as Google sends them.
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Allow,
        MaxDepth = 512,
    };

    private static readonly SearchValues<char> PrefixCharacters = SearchValues.Create(")]}'&,;:()0123456789 \r\nwhilefor/");

    /// <summary>An object or array that the reader is in.</summary>
    /// <param name="Parent">The one around it.</param>
    /// <param name="IsArray">Whether it is an array.</param>
    /// <param name="Kind">What the name that it belongs to says about the values in it.</param>
    /// <param name="FieldName">The name that it belongs to.</param>
    private sealed record Container(Container? Parent, bool IsArray, NameKind Kind, string FieldName)
    {
        public string Property { get; set; } = "";

        /// <summary>In <c>{"name": "password", "value": "x"}</c> and in <c>[["password", "x"]]</c>, the name "password".</summary>
        public string PairName { get; set; } = "";

        /// <summary>The values so far, for an array.</summary>
        public int Count { get; set; }

        /// <summary>A value that was read before the name that it belongs to, or before it is known to be one of a pair.</summary>
        public JsonValue? Pending { get; set; }

        /// <summary>The name of the next value.</summary>
        public string Name => IsArray ? FieldName : Property;

        public bool IsValue => !IsArray && SecretNames.IsValueField(Property);
    }

    private sealed record JsonValue(int Start, int Length, string Text, bool IsNumber);

    /// <summary>The changes to a document, by position. A later one for the same value replaces the earlier one.</summary>
    private sealed class Edits : Dictionary<int, (int Length, string Text)>
    {
        public void Set(JsonValue value, string text) => this[value.Start] = (value.Length, text);
    }

    /// <summary>
    /// Redacts JSON, also after a prefix such as <c>)]}'</c>. Only the hidden values change, and the rest stays as it was
    /// sent. When the text ends too early or has a mistake, the part after it is redacted as text, and hidden as a whole
    /// when it belongs to a secret.
    /// </summary>
    /// <returns>The redacted text, or null when it is not JSON.</returns>
    private string? RedactJson(string text, int depth)
    {
        var start = JsonStart(text);
        if (start < 0)
            return null;
        // r["token"]="x" begins like a call with JSON in it.
        if (start > 0 && HideInScript(text) is var hidden && hidden != text)
            (text, start) = (hidden, JsonStart(hidden));
        if (start < 0)
            return null;
        // .NET cannot read a damaged file either, and in the rest of one it is not known which name a value has.
        var isSettingsFile = _isForSettings && depth == 0;
        var bytes = Encoding.UTF8.GetBytes(text[start..]);
        // Decided before any value is looked at, so that no value is redacted twice.
        if (!IsJson(bytes))
            return isSettingsFile ? SecretRedactor.MarkLines(text, Mark) : null;

        var edits = new Edits();
        Container? container = null;
        var reader = new Utf8JsonReader(bytes, Reading);
        var read = 0;
        try
        {
            while (reader.Read())
            {
                container = RedactToken(ref reader, container, edits, depth);
                read = (int)reader.BytesConsumed;
            }
            read = bytes.Length;
        }
        catch (JsonException)
        {
        }

        var result = new StringBuilder(text.Length).Append(text, 0, start);
        var copied = 0;
        foreach (var (at, edit) in edits.OrderBy(e => e.Key))
        {
            result.Append(Encoding.UTF8.GetString(bytes, copied, at - copied)).Append(edit.Text);
            copied = at + edit.Length;
        }
        result.Append(Encoding.UTF8.GetString(bytes, copied, read - copied));
        if (read == bytes.Length)
            return result.ToString();

        var rest = Encoding.UTF8.GetString(bytes, read, bytes.Length - read);
        return result.Append(
            isSettingsFile && rest.Any(char.IsLetterOrDigit) ? SecretRedactor.MarkLines(rest, Mark)
            : IsInSecret(container) ? " \"REDACTED: the rest could not be read\""
            : LooksLikeMarkup().IsMatch(rest) ? RedactMarkup(rest, isXml: false, depth)
            : RedactPlain(rest, depth)).ToString();
    }

    private int JsonStart(string text)
    {
        var start = text.AsSpan().IndexOfAnyExcept("\uFEFF \t\r\n");
        if (start < 0)
            return -1;
        if (text[start] is '{' or '[' or '"')
            return start;
        // Settings can begin with a comment. In traffic, that is mostly a script.
        if (_isForSettings && IsComment(text.AsSpan(start)))
            return start;
        // )]}'  while(1);  for(;;);  and the number in front of a Socket.IO message
        var json = text.AsSpan(start, Math.Min(32, text.Length - start)).IndexOfAny('{', '[');
        return json > 0 && text.AsSpan(start, json).IndexOfAnyExcept(PrefixCharacters) < 0 ? start + json : -1;
    }

    private static bool IsComment(ReadOnlySpan<char> text) => text is ['/', '/' or '*', ..];

    /// <summary>
    /// Whether all of a text is JSON, or it begins with an object or array that has a value in it. "[info] text" is not
    /// JSON, and neither is a word in quotes with more text behind it.
    /// </summary>
    private static bool IsJson(byte[] bytes)
    {
        var reader = new Utf8JsonReader(bytes, Reading);
        var tokens = 0;
        var hasContainer = false;
        try
        {
            while (reader.Read())
            {
                tokens += reader.TokenType == JsonTokenType.Comment ? 0 : 1;
                hasContainer |= reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray;
            }
            return tokens > 0;
        }
        catch (JsonException)
        {
            return hasContainer && tokens > 1;
        }
    }

    private static bool IsInSecret(Container? container) =>
        container is not null
        && (KindOf(container) is NameKind.Secret or NameKind.Cookie || (container.IsValue && PairKind(container) != NameKind.Ordinary));

    private Container? RedactToken(ref Utf8JsonReader reader, Container? container, Edits edits, int depth)
    {
        switch (reader.TokenType)
        {
            // Settings that are switched off stay in comments.
            case JsonTokenType.Comment:
                var comment = Encoding.UTF8.GetString(reader.ValueSpan);
                if (RedactPlain(comment, depth + 1) is var redactedComment && redactedComment != comment)
                    edits[(int)reader.TokenStartIndex + 2] = (reader.ValueSpan.Length, redactedComment);
                return container;

            case JsonTokenType.StartObject or JsonTokenType.StartArray:
                var kind = container is null ? NameKind.Ordinary : KindOf(container);
                if (container is { IsValue: true } && kind == NameKind.Ordinary)
                    kind = PairKind(container);
                if (container is not null)
                    container.Count++;
                return new Container(container, reader.TokenType == JsonTokenType.StartArray, kind, container?.Name ?? "");

            // Two plain words are names in a list.
            case JsonTokenType.EndArray when container is { Count: 2, Pending: { } second, Parent.IsArray: true } && !second.Text.All(char.IsLetter):
                HideOfPair(container, second, edits);
                return container.Parent;

            case JsonTokenType.EndObject or JsonTokenType.EndArray:
                return container?.Parent;

            case JsonTokenType.PropertyName:
                var name = ValueOf(ref reader);
                container!.Property = name.Text;
                if (RedactName(name.Text) is var redactedName && redactedName != name.Text)
                    edits.Set(name, Quote(redactedName));
                return container;

            case JsonTokenType.String or JsonTokenType.Number:
                RedactValue(ValueOf(ref reader), container, edits, depth);
                break;
        }
        if (container is not null)
            container.Count++;
        return container;
    }

    private void RedactValue(JsonValue value, Container? container, Edits edits, int depth)
    {
        if (container is not null && (value.IsNumber ? IsSecretNumber(container, value.Text) : IsSecretString(container, value.Text)))
        {
            HideValue(value, edits, IsConnection(container));
            return;
        }

        if (value.IsNumber)
        {
            if (ReplaceKnown(value.Text, Mark) == Mark)
                edits.Set(value, "0");
        }
        else
        {
            var redacted = container?.Property.Equals("pseudocode", StringComparison.OrdinalIgnoreCase) == true
                ? RedactCode(value.Text, isCSharp: false)
                : RedactAny(value.Text, null, depth + 1);
            if (redacted != value.Text)
                edits.Set(value, Quote(InOneLine(redacted)));
        }
        if (container is not null)
            FindPair(container, value, edits);
    }

    /// <summary>Remembers names and values that belong together, and hides a value when its name comes after it.</summary>
    private void FindPair(Container container, JsonValue value, Edits edits)
    {
        if (container.IsArray)
        {
            if (container.Count == 0 && !value.IsNumber)
                container.PairName = value.Text;
            else if (container.Count == 1)
                container.Pending = value;
        }
        else if (container.IsValue)
        {
            container.Pending = value;
        }
        else if (!value.IsNumber && SecretNames.IsNameField(container.Property) && SecretNames.Of(value.Text, isParameter: true) != NameKind.Ordinary)
        {
            container.PairName = value.Text;
            if (container.Pending is { } pending)
                HideOfPair(container, pending, edits);
        }
    }

    private void HideOfPair(Container container, JsonValue value, Edits edits)
    {
        if (IsSecretField(container.PairName, value.Text, isParameter: true))
            HideValue(value, edits, SecretNames.IsConnection(container.PairName));
    }

    private void HideValue(JsonValue value, Edits edits, bool isConnection)
    {
        if (value.IsNumber)
            edits.Set(value, "0");
        else if (Hide(value.Text, Mark, isConnection) is var hidden && hidden != value.Text)
            edits.Set(value, Quote(InOneLine(hidden)));
    }

    /// <summary>Whether the name that makes the next value a secret is that of a connection string, as in <c>{"ConnectionStrings": {"Shop": "x"}}</c>.</summary>
    private static bool IsConnection(Container container)
    {
        if (container.IsValue && container.PairName.Length > 0)
            return SecretNames.IsConnection(container.PairName);
        for (var at = container; at is not null; at = at.Parent)
        {
            if (SecretNames.Of(at.Name) == NameKind.Secret)
                return SecretNames.IsConnection(at.Name);
        }
        return false;
    }

    private static NameKind PairKind(Container container) => SecretNames.Of(container.PairName, isParameter: true);

    private static bool IsSecretString(Container container, string value)
    {
        if (container.IsValue && container.PairName.Length > 0 && IsSecretField(container.PairName, value, isParameter: true))
            return true;
        var kind = KindOf(container);
        // {"cookies": {"SID": "x"}} holds values, and {"cookies": ["SID"]} holds names.
        if (container is { IsArray: false, Kind: NameKind.Cookie } && kind == NameKind.Cookie)
            return !SecretNames.IsNameField(container.Property) && !SecretValues.IsNoValue(value);
        return SecretValues.IsSecret(kind, value) && !SecretNames.IsHarmlessNumber(container.Name, value) && !SecretNames.IsNameOfHolder(container.Name, value);
    }

    /// <summary>A number needs a name of its own that says that it is a secret: a "pin" on a map has numbers in it.</summary>
    private static bool IsSecretNumber(Container container, string value) =>
        SecretNames.IsSecretNumber(container.Name, value)
        || (value.Length >= 4 && container.Kind == NameKind.Secret && SecretNames.Of(container.Name) != NameKind.Ordinary && !SecretNames.IsHarmlessNumber(container.Name, value))
        || (container.IsValue && SecretNames.IsSecretNumber(container.PairName, value))
        || (IsSessionId(container) && SecretNames.IsSecretNumber("sessionId", value));

    private static bool IsSessionId(Container container) =>
        !container.IsArray && SecretNames.IsId(container.Property) && SecretNames.IsSession(container.FieldName);

    /// <summary>What is known about the next value of a container: by its own name, or else by the names around it.</summary>
    private static NameKind KindOf(Container container)
    {
        if (container.IsArray)
            return container.Kind;
        // In a list of sessions, the id can also be that of a talk or a workout.
        if (IsSessionId(container))
            return container.FieldName.EndsWith('s') && !container.FieldName.EndsWith("sess", StringComparison.OrdinalIgnoreCase) ? NameKind.Unsure : NameKind.Secret;
        var own = SecretNames.Of(container.Property);
        if (container.Kind == NameKind.Secret && own == NameKind.Ordinary && SecretNames.IsPossibleDescription(container.Property))
            return NameKind.Described;
        if (container.Kind == NameKind.Described && own is NameKind.Ordinary or NameKind.Unlikely && !SecretNames.IsDescription(container.Property))
            return NameKind.Described;
        if (container.Kind == NameKind.Unsure && own == NameKind.Unlikely) // {"auth": {"key": "x"}}
            return NameKind.Unsure;
        return container.Kind is NameKind.Secret or NameKind.Cookie && own != NameKind.Secret && !SecretNames.IsDescription(container.Property)
            ? container.Kind
            : own;
    }

    /// <summary>A string or number. One with half of a surrogate pair cannot be decoded, and is taken as it is written.</summary>
    private static JsonValue ValueOf(ref Utf8JsonReader reader)
    {
        var start = (int)reader.TokenStartIndex;
        var raw = Encoding.UTF8.GetString(reader.ValueSpan);
        if (reader.TokenType == JsonTokenType.Number)
            return new JsonValue(start, reader.ValueSpan.Length, raw, IsNumber: true);
        try
        {
            return new JsonValue(start, reader.ValueSpan.Length + 2, reader.GetString()!, IsNumber: false);
        }
        catch (InvalidOperationException)
        {
            return new JsonValue(start, reader.ValueSpan.Length + 2, raw, IsNumber: false);
        }
    }

    private static string Quote(string value) => $"\"{JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\"";
}
