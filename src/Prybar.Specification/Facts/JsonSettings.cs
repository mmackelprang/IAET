using System.Text;
using System.Text.Json;

namespace Prybar.Specification.Facts;

/// <summary>Reads an <c>appsettings.json</c> with the rules of .NET: comments and trailing commas are allowed, and 64 levels.</summary>
internal static class JsonSettings
{
    private const string ConnectionStrings = "ConnectionStrings:";

    /// <summary>An object or a list.</summary>
    /// <param name="path">Its name with those around it; null when that is too long.</param>
    /// <param name="isList">Whether it is a list.</param>
    /// <param name="line">Where its name or, in a list, the object starts.</param>
    /// <param name="column">The place in that line.</param>
    private sealed class Container(string? path, bool isList, int line, int column)
    {
        public string? Path => path;
        public bool IsList => isList;
        public int Line => line;
        public int Column => column;
        public int Count { get; set; }

        /// <summary>The name before the next value, with its place.</summary>
        public (string Name, int Line, int Column) Property { get; set; }
    }

    /// <summary>Returns why the file cannot be read, or null.</summary>
    public static string? Read(SettingsList found, string text)
    {
        try
        {
            return ReadAll(found, Encoding.UTF8.GetBytes(text));
        }
        catch (JsonException ex)
        {
            return $"it cannot be parsed as JSON (line {ex.LineNumber + 1}), so there are no facts from it.{(found.HasChanges ? " Hidden lines can be the reason." : "")}";
        }
        catch (InvalidOperationException) // An escape such as \ud800, which is half a character.
        {
            return "it has a text that is not valid, so there are no facts from it.";
        }
    }

    private static string? ReadAll(SettingsList found, byte[] bytes)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var around = new Stack<Container>();
        var (at, line, column) = (0, 1, 0);
        while (reader.Read())
        {
            // The place of the token, counted on from the one before it.
            var passed = bytes.AsSpan(at, (int)reader.TokenStartIndex - at);
            var lineEnd = passed.LastIndexOf((byte)'\n');
            line += passed.Count((byte)'\n');
            column = Encoding.UTF8.GetCharCount(passed[(lineEnd + 1)..]) + (lineEnd < 0 ? column : 0);
            at = (int)reader.TokenStartIndex;

            if (around.Count == 0 && reader.TokenType != JsonTokenType.StartObject)
                return "its content is not an object with names, so there are no facts from it.";
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    around.Peek().Property = (reader.GetString()!, line, column);
                    break;
                case JsonTokenType.StartObject or JsonTokenType.StartArray:
                    var isList = reader.TokenType == JsonTokenType.StartArray;
                    if (around.TryPeek(out var outer))
                    {
                        var (path, startLine, startColumn) = Next(outer, line, column);
                        around.Push(new Container(path, isList, startLine, startColumn));
                    }
                    else
                    {
                        around.Push(new Container("", isList, line, column));
                    }
                    break;
                case JsonTokenType.EndObject or JsonTokenType.EndArray:
                    var ended = around.Pop();
                    if (ended.Count == 0 && around.Count > 0)
                        Add(ended.Path, ended.IsList ? "[]" : "{}", ended.Line, ended.Column);
                    break;
                default:
                    var (name, nameLine, nameColumn) = Next(around.Peek(), line, column);
                    Add(name, reader.TokenType == JsonTokenType.String ? TextOf(reader.GetString()!) : Encoding.UTF8.GetString(reader.ValueSpan), nameLine, nameColumn);
                    break;
            }
        }
        return null;

        void Add(string? path, string value, int startLine, int startColumn)
        {
            if (path is null)
            {
                found.Note($"settings whose name has more than {SettingsList.MaxSubject} characters were left out", startLine);
                return;
            }
            found.Add("", new Setting(path, value, startLine, startColumn)
            {
                LastLine = line,
                IsConnection = path.StartsWith(ConnectionStrings, StringComparison.OrdinalIgnoreCase),
            });
        }
    }

    /// <summary>In quotes when it would look like a value that is no text.</summary>
    private static string TextOf(string text) => text is "null" or "true" or "false" or "[]" or "{}" ? $"\"{text}\"" : text;

    /// <summary>The name of the next value in an object or list, and where it starts.</summary>
    private static (string? Path, int Line, int Column) Next(Container around, int line, int column)
    {
        var number = around.Count++;
        var (name, startLine, startColumn) = around.IsList ? (number.ToString(System.Globalization.CultureInfo.InvariantCulture), line, column) : around.Property;
        if (around.Path is null || around.Path.Length + name.Length >= SettingsList.MaxSubject)
            return (null, startLine, startColumn);
        return (around.Path.Length == 0 ? name : $"{around.Path}:{name}", startLine, startColumn);
    }
}
