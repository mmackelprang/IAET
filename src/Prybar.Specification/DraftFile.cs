using System.Text;
using System.Text.Json;
using Prybar.Core.Models;
using Prybar.Core.Utilities;

namespace Prybar.Specification;

/// <param name="Facts">The facts that could be read.</param>
/// <param name="Entries">The entries that could be read.</param>
/// <param name="Unreadable">The ids of the other ones, with their places.</param>
/// <param name="Texts">All texts that the agent worded itself, with their places.</param>
/// <param name="Problems">What does not have the form of a draft.</param>
/// <param name="HasList">Whether the file has a list of entries of which every item is an object.</param>
internal sealed record ParsedDraft(IReadOnlyList<DraftItem<SpecFact>> Facts, IReadOnlyList<DraftItem<SpecEntry>> Entries, IReadOnlyDictionary<string, string> Unreadable,
    IReadOnlyList<DraftItem<string>> Texts, IReadOnlyList<string> Problems, bool HasList)
{
    /// <summary>The ids that an update retires.</summary>
    public IReadOnlyList<DraftItem<string>> Remove { get; init; } = [];
}

/// <summary>
/// Reads the file that an agent wrote. It is read by hand and not by the serializer, which stops at the first problem: an
/// agent gets all of them at once, each with its place and what is allowed there.
/// </summary>
internal static class DraftFile
{
    public const int MaxBytes = 5 * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static readonly string[] FactProperties = ["id", "subject", "value", "quote", "file", "line", "limitations"];
    private static readonly string[] SetByPrybar = ["kind", "sha256", "evidence", "byAgent"];

    /// <summary>The properties of an entry, with the kind of entry that has it; null for all kinds.</summary>
    internal static readonly (string Name, EntryKind? Of)[] EntryProperties =
    [
        ("id", null), ("kind", null), ("title", null), ("text", null), ("certainty", null), ("basedOn", null), ("reason", null),
        ("feature", EntryKind.Requirement), ("looksLikeDefect", EntryKind.Requirement), ("noTestReason", EntryKind.Requirement),
        ("design", EntryKind.Design),
        ("given", EntryKind.Test), ("when", EntryKind.Test), ("then", EntryKind.Test), ("covers", EntryKind.Test), ("expectedFrom", EntryKind.Test),
        ("whyItMatters", EntryKind.Question), ("proposedAnswer", EntryKind.Question), ("affects", EntryKind.Question), ("importance", EntryKind.Question), ("topic", EntryKind.Question),
    ];

    /// <exception cref="InvalidDataException">There is no such file, or it is too large.</exception>
    /// <exception cref="IOException">It cannot be read.</exception>
    public static async Task<ParsedDraft> ReadAsync(string path, bool isUpdate, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("--file has no name of a file. Nothing was changed.");
        try
        {
            var stream = await FileInUse.OpenReadAsync(path, ct).ConfigureAwait(false);
            await using var closing = stream.ConfigureAwait(false);
            var content = new byte[MaxBytes + 1];
            var length = await stream.ReadAtLeastAsync(content, content.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (length > MaxBytes)
                throw new InvalidDataException($"The draft {path} is larger than {MaxBytes / 1024 / 1024} MB, so it was not read. Nothing was changed.");
            return Parse(content.AsMemory(0, length), isUpdate);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException($"The draft {path} does not exist. Nothing was changed.", ex);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException($"{path} is not the name of a file. Nothing was changed.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"The draft {path} cannot be read: {ex.Message} Nothing was changed.", ex);
        }
    }

    public static ParsedDraft Parse(ReadOnlyMemory<byte> content, bool isUpdate = false)
    {
        try
        {
            StrictUtf8.GetCharCount(content.Span);
            if (content.Span.StartsWith("\uFEFF"u8))
                content = content[3..];
            using var document = JsonDocument.Parse(content);
            var reader = new Reader();
            reader.Read(document.RootElement, isUpdate);
            return reader.ToDraft();
        }
        catch (DecoderFallbackException)
        {
            return Failed("the file is not UTF-8. Save it as UTF-8.");
        }
        catch (JsonException ex)
        {
            var place = ex.LineNumber is { } line ? $"line {line + 1}, byte {ex.BytePositionInLine + 1}: " : "";
            return Failed($"{place}this is not JSON. {ex.Message}");
        }
        catch (InvalidOperationException)
        {
            // Such an escape is valid JSON, and only fails when it becomes a text.
            return Failed("a text has half of a character, such as \\ud83d without the second part. Write the whole character.");
        }

        static ParsedDraft Failed(string problem) => new([], [], new Dictionary<string, string>(), [], [problem], false);
    }

    private static string NameOf<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private sealed class Reader
    {
        private readonly List<string> _problems = [];
        private int _lostValues;
        private bool _hasList;
        private readonly List<DraftItem<SpecFact>> _facts = [];
        private readonly List<DraftItem<SpecEntry>> _entries = [];
        private IReadOnlyList<DraftItem<string>> _remove = [];
        private readonly Dictionary<string, string> _unreadable = new(StringComparer.Ordinal);
        private readonly List<DraftItem<string>> _texts = [];

        public ParsedDraft ToDraft() => new(_facts, _entries, _unreadable, _texts, _problems, _hasList) { Remove = _remove };

        public void Read(JsonElement root, bool isUpdate)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                _problems.Add("the file has to be an object with \"facts\" and \"entries\".");
                return;
            }
            var hasRemove = root.TryGetProperty("remove", out _);
            var top = new Item(this, root, "", "", isUpdate || hasRemove ? ["facts", "entries", "remove"] : ["facts", "entries"], []);
            ReadList(top, "facts", ReadFact, isUpdate);
            ReadList(top, "entries", ReadEntry, isUpdate);
            if (hasRemove && !isUpdate)
                _problems.Add("remove: this belongs to an update. Add --update, or leave the list out: without --update, what the draft leaves out is retired.");
            else
                _remove = DraftItem<string>.Of("remove", top.List("remove"));
            _texts.AddRange(_remove);
            if (isUpdate && _problems.Count == 0 && _facts.Count + _entries.Count + _remove.Count == 0)
                _problems.Add("the draft names nothing to add, change or remove. Write it in \"facts\", \"entries\" or \"remove\".");
            _hasList = top.Has("entries") && top["entries"].ValueKind == JsonValueKind.Array && top["entries"].EnumerateArray().All(e => e.ValueKind == JsonValueKind.Object);
        }

        private void ReadList(Item top, string name, Action<JsonElement, string> read, bool isUpdate)
        {
            if (!top.Has(name) && isUpdate)
                return;
            if (!top.Has(name))
                _problems.Add($"{name}: it is missing. Write \"{name}\": [] when there are none{(name == "entries" ? "; entries that are left out are retired" : "")}.");
            else if (top[name].ValueKind != JsonValueKind.Array)
                _problems.Add($"{name}: this has to be a list.");
            else
            {
                foreach (var (index, element) in top[name].EnumerateArray().Index())
                {
                    if (element.ValueKind == JsonValueKind.Object)
                        read(element, $"{name}[{index}]");
                    else
                        _problems.Add($"{name}[{index}]: this has to be an object.");
                }
            }
        }

        private void ReadFact(JsonElement element, string place)
        {
            var before = _lostValues;
            var item = new Item(this, element, place, IdOf(element), FactProperties, SetByPrybar);
            var fact = new SpecFact
            {
                Id = item.Text("id"), Kind = FactKind.Code, Subject = item.Text("subject"), Value = item.Text("value"), Quote = item.Text("quote"), File = item.Text("file"),
                Line = item.Number("line", null, "the number of the line in the copy, counted from 1", n => n >= 1), Sha256 = "", Evidence = EvidenceKind.Derivation, ByAgent = true,
                Limitations = item.List("limitations"),
            };
            // The quote is not the agent's own text, and it has to be in the copy, where credentials are hidden.
            Keep(_facts, fact, fact.Id, place, item.Written, before, [("id", fact.Id), ("subject", fact.Subject), ("value", fact.Value), .. fact.Limitations.Select(l => ("limitations", (string?)l))]);
        }

        private void ReadEntry(JsonElement element, string place)
        {
            var before = _lostValues;
            var item = new Item(this, element, place, IdOf(element), [.. EntryProperties.Select(p => p.Name)], []);
            var kind = item.Choice<EntryKind>("kind", isRequired: true);
            var entry = new SpecEntry
            {
                Id = item.Text("id"), Kind = kind ?? default, Title = item.Text("title"), Text = item.Text("text"),
                // The merger refuses "confirmed" and says why.
                Certainty = item.Choice<Certainty>("certainty", isRequired: true, Certainty.Confirmed) ?? default,
                BasedOn = item.List("basedOn"), Reason = item.Optional("reason"), Feature = item.Optional("feature"), Design = item.Choice<DesignKind>("design", isRequired: false),
                LooksLikeDefect = item.Flag("looksLikeDefect"), NoTestReason = item.Optional("noTestReason"),
                Given = item.Optional("given"), When = item.Optional("when"), Then = item.Optional("then"), Covers = item.List("covers"), ExpectedFrom = item.Optional("expectedFrom"),
                WhyItMatters = item.Optional("whyItMatters"), ProposedAnswer = item.Optional("proposedAnswer"), Affects = item.List("affects"),
                Topic = item.Choice<QuestionTopic>("topic", isRequired: false),
                Importance = item.Number("importance", 3, "1 (most important), 2 or 3", _ => true), // The merger checks the range.
            };
            if (kind is not null)
                CheckKind(item, entry);
            Keep(_entries, entry, entry.Id, place, item.Written, before,
            [
                ("id", entry.Id), ("title", entry.Title), ("text", entry.Text), ("reason", entry.Reason), ("noTestReason", entry.NoTestReason), ("given", entry.Given), ("when", entry.When),
                ("then", entry.Then), ("expectedFrom", entry.ExpectedFrom), ("whyItMatters", entry.WhyItMatters), ("proposedAnswer", entry.ProposedAnswer), ("feature", entry.Feature),
                .. entry.BasedOn.Select(i => ("basedOn", (string?)i)), .. entry.Covers.Select(i => ("covers", (string?)i)), .. entry.Affects.Select(i => ("affects", (string?)i)),
            ]);
        }

        /// <summary>What another kind of entry has would be stored and never shown. An entry copied from spec.json has the empty values.</summary>
        private void CheckKind(Item item, SpecEntry entry)
        {
            foreach (var (name, of) in EntryProperties)
            {
                if (of is null || of == entry.Kind || !item.Has(name))
                    continue;
                var isEmpty = name switch
                {
                    "looksLikeDefect" => !entry.LooksLikeDefect,
                    "importance" => entry.Importance == 3,
                    "covers" => entry.Covers.Count == 0,
                    "affects" => entry.Affects.Count == 0,
                    _ => item[name].ValueKind == JsonValueKind.Null,
                };
                if (!isEmpty)
                    _problems.Add($"{item.At(name)}: only a {EntryRules.NameOf(of.Value)} has this. Leave it out of a {EntryRules.NameOf(entry.Kind)}.");
            }
        }

        private void Keep<T>(List<DraftItem<T>> items, T value, string id, string place, IReadOnlySet<string> written, int before, IEnumerable<(string Property, string? Text)> texts)
        {
            // An id is part of the message, so what could be a credential in it is not shown.
            _texts.AddRange(texts.Where(t => !string.IsNullOrEmpty(t.Text)).Select(t => new DraftItem<string>($"{place}.{t.Property}", t.Text!)));
            // With a superfluous property, the rest of the item can still be judged.
            if (_lostValues == before)
                items.Add(new(place, value) { Written = written });
            else if (id.Length > 0)
                _unreadable.TryAdd(id, place);
        }

        private static string IdOf(JsonElement element) => element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString()! : "";

        /// <summary>One object of the draft. Each value that does not fit is reported and replaced by an empty one.</summary>
        private sealed class Item
        {
            private readonly Reader _reader;
            private readonly string _place;
            private readonly string _id;
            private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

            public Item(Reader reader, JsonElement element, string place, string id, string[] allowed, string[] setByPrybar)
            {
                (_reader, _place, _id) = (reader, place, id);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!seen.Add(property.Name))
                        Add(property.Name, "this is there twice. Keep one of them.");
                    else if (allowed.Contains(property.Name))
                        _values[property.Name] = property.Value;
                    else if (setByPrybar.Contains(property.Name))
                        Add(property.Name, "Prybar sets this itself. Leave it out.");
                    else if (Array.Find(allowed, a => a.Equals(property.Name, StringComparison.OrdinalIgnoreCase)) is { } meant)
                        Add(property.Name, $"write it as {meant}.");
                    else
                        Add(property.Name, $"there is no such property. Allowed: {string.Join(", ", allowed)}.");
                }
            }

            public JsonElement this[string name] => _values[name];

            /// <summary>The names of the properties that have a value.</summary>
            public IReadOnlySet<string> Written => _values.Where(v => v.Value.ValueKind != JsonValueKind.Null).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);

            public bool Has(string name) => _values.ContainsKey(name);

            public string At(string name) => _place.Length == 0 ? name : _id.Length == 0 ? $"{_place}.{name}" : DraftMerger.At(_place, name, _id);

            private void Add(string name, string message) => _reader._problems.Add($"{At(name)}: {message}");

            private void Lose(string name, string message)
            {
                _reader._lostValues++;
                Add(name, message);
            }

            public string Text(string name)
            {
                if (!_values.TryGetValue(name, out var value))
                    Lose(name, "it is missing.");
                else if (value.ValueKind != JsonValueKind.String)
                    Lose(name, "this has to be a text.");
                else if (string.IsNullOrWhiteSpace(value.GetString()))
                    Lose(name, "it is empty.");
                else
                    return value.GetString()!;
                return "";
            }

            public string? Optional(string name) => !_values.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null ? null : Text(name);

            public bool Flag(string name)
            {
                if (_values.TryGetValue(name, out var value) && value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    Lose(name, "this has to be true or false, without quotes.");
                return value.ValueKind == JsonValueKind.True;
            }

            public int Number(string name, int? otherwise, string what, Predicate<int> fits)
            {
                if (!_values.TryGetValue(name, out var value))
                {
                    if (otherwise is null)
                        Lose(name, $"it is missing. It is {what}.");
                    return otherwise ?? 0;
                }
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && fits(number))
                    return number;
                Lose(name, $"this has to be a number: {what}.");
                return otherwise ?? 0;
            }

            /// <param name="name">The property.</param>
            /// <param name="isRequired">Whether it has to be there.</param>
            /// <param name="notNamed">A value that is read, but not offered.</param>
            public T? Choice<T>(string name, bool isRequired, T? notNamed = null) where T : struct, Enum
            {
                var allowed = string.Join(", ", Enum.GetValues<T>().Where(v => !v.Equals(notNamed)).Select(NameOf));
                if (!_values.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null && !isRequired)
                {
                    if (isRequired)
                        Lose(name, $"it is missing. Allowed: {allowed}.");
                    return null;
                }
                foreach (var choice in Enum.GetValues<T>())
                {
                    if (value.ValueKind == JsonValueKind.String && value.GetString() == NameOf(choice))
                        return choice;
                }
                Lose(name, $"this value is not allowed. Allowed: {allowed}.");
                return null;
            }

            public IReadOnlyList<string> List(string name)
            {
                if (!_values.TryGetValue(name, out var value))
                    return [];
                if (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())))
                    return [.. value.EnumerateArray().Select(v => v.GetString()!)];
                Lose(name, "this has to be a list of texts, and none of them empty.");
                return [];
            }
        }
    }
}
