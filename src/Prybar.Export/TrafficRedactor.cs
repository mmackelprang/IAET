using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using Prybar.Catalog;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Export.Generators;
using Prybar.Native;

namespace Prybar.Export;

/// <summary>
/// Hides credentials in captured traffic and in files made from it, before they leave Prybar. The catalog keeps the real
/// values, because replay needs them.
/// <para>
/// A value is hidden when it is stored with <c>prybar secrets set</c>, when its name says that it is a secret
/// (<see cref="SecretNames"/>), when it has a known form (<see cref="KnownForms"/>), or when it was hidden for one of
/// these reasons elsewhere in the same session. Names, structure and JSON types stay.
/// </para>
/// <para>
/// The format of a text is decided first, and then each part is read once by the reader of that format. A part that is
/// itself a document, such as JSON in a parameter of a URL, goes one level deeper. After <see cref="MaxDepth"/> levels it
/// is hidden, which bounds time and stack for hostile input.
/// </para>
/// </summary>
public sealed partial class TrafficRedactor
{
    internal const int MaxDepth = 8;

    private const string Mark = "[REDACTED]";

    /// <summary>For URLs, names and schemas, where brackets have a meaning.</summary>
    internal const string UrlMark = "REDACTED_SECRET";

    /// <summary>For the name of a server, which cannot have an underscore or capitals.</summary>
    private const string ServerMark = "redacted-secret";

    private const string HeaderMark = "<REDACTED>";

    /// <summary>The names in a C# record are cut after so many characters.</summary>
    private const int MaxMember = 120;

    private readonly IReadOnlyCollection<KeyValuePair<string, string>> _stored;
    private readonly HashSet<string> _learned;
    private readonly Lazy<KnownSecrets> _known;

    /// <summary>The known secrets as they are in the names of a C# record.</summary>
    private readonly Lazy<KnownSecrets> _members;

    /// <summary>Whether this instance collects secrets, and its results are thrown away.</summary>
    private readonly bool _isLearning;

    /// <summary>Whether this instance reads the settings file of a program: see <see cref="RedactSettings"/>.</summary>
    private readonly bool _isForSettings;

    private readonly Lazy<TrafficRedactor> _forSettings;

    /// <param name="storedSecrets">Names and values of secrets that are removed wherever they are.</param>
    public TrafficRedactor(IEnumerable<KeyValuePair<string, string>>? storedSecrets = null)
        : this([.. storedSecrets ?? []], [], isLearning: false)
    {
    }

    private TrafficRedactor(IReadOnlyCollection<KeyValuePair<string, string>> stored, HashSet<string> learned, bool isLearning, bool isForSettings = false)
    {
        _stored = stored;
        _learned = learned;
        _isLearning = isLearning;
        _isForSettings = isForSettings;
        _forSettings = new Lazy<TrafficRedactor>(() => new TrafficRedactor(stored, learned, isLearning: false, isForSettings: true));
        _known = new Lazy<KnownSecrets>(() => isLearning ? KnownSecrets.None : new KnownSecrets(stored, learned));
        _members = new Lazy<KnownSecrets>(() => new KnownSecrets([], stored.Select(s => s.Value).Concat(learned)
            .Where(v => !KnownSecrets.IsCommon(v))
            .Select(v => CSharpNames.ToPascalCase(v[..Math.Min(v.Length, 4 * MaxMember)]))
            .Select(v => v[..Math.Min(v.Length, MaxMember)]).Where(v => !KnownSecrets.IsCommon(v))));
    }

    /// <summary>
    /// A redactor that removes the stored secrets of all projects. A session does not say which project it belongs to,
    /// and a secret of another project must not be exported either.
    /// </summary>
    public static async Task<TrafficRedactor> CreateAsync(ISecretsStore? secrets, CancellationToken ct = default)
    {
        var stored = new List<KeyValuePair<string, string>>();
        foreach (var secret in secrets is null ? [] : await secrets.ListAllAsync(ct).ConfigureAwait(false))
        {
            stored.Add(secret);
            // Someone who writes the file by hand can put quotes around a value.
            if (secret.Value is ['"', .., '"'] or ['\'', .., '\''] && secret.Value.Length > 2)
                stored.Add(new(secret.Key, secret.Value[1..^1]));
        }
        return new TrafficRedactor(stored);
    }

    /// <summary>Stored secrets that are not looked for, because they are too short or only the address of a server.</summary>
    public int IgnoredSecrets => _stored.Count(s => !KnownSecrets.IsLongEnough(s.Value));

    public bool HasStoredSecrets => _stored.Count > 0;

    /// <summary>How many places of a finished document show that a value was hidden.</summary>
    public static int CountHidden(string document) => AnyMark().Count(document);

    /// <summary>
    /// A redactor that also hides the secrets of this session where nothing tells what they are, such as an access token
    /// from the sign-in that is later part of a path.
    /// </summary>
    public TrafficRedactor WithSecretsOf(IEnumerable<CapturedRequest> requests, IEnumerable<CapturedStream> streams)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(streams);

        var learned = new HashSet<string>(_learned, StringComparer.Ordinal);
        var learner = new TrafficRedactor(_stored, learned, isLearning: true);
        Parallel.ForEach(requests, request => learner.Redact(request)); // A session can have a hundred megabytes.
        foreach (var stream in streams)
            learner.Redact(stream);
        return new TrafficRedactor(_stored, learned, isLearning: false);
    }

    /// <summary>The same for all sessions of a catalog, for files that do not say which session they are from.</summary>
    public async Task<TrafficRedactor> WithSecretsOfAsync(IEndpointCatalog catalog, IStreamCatalog streams, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(streams);
        var result = this;
        foreach (var session in await catalog.ListSessionsAsync(ct).ConfigureAwait(false))
        {
            result = result.WithSecretsOf(
                await catalog.GetRequestsBySessionAsync(session.Id, ct).ConfigureAwait(false),
                await streams.GetStreamsBySessionAsync(session.Id, ct).ConfigureAwait(false));
        }
        return result;
    }

    /// <summary>The same with the stored secrets of another redactor.</summary>
    public TrafficRedactor WithStoredSecretsOf(TrafficRedactor other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new TrafficRedactor(other._stored, _learned, isLearning: false);
    }

    /// <summary>Redacts the path of a JSON field, such as <c>$.user.name</c>.</summary>
    public string RedactFieldPath(string path) => RedactName(path);

    public CaptureSessionInfo Redact(CaptureSessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session with
        {
            Name = RedactText(session.Name),
            TargetApplication = RedactText(session.TargetApplication),
            Profile = RedactText(session.Profile),
        };
    }

    public CapturedRequest Redact(CapturedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request with
        {
            Url = RedactUrl(request.Url),
            RequestHeaders = RedactEach(request.RequestHeaders, RedactHeader),
            RequestBody = RedactBody(request.RequestBody, ContentTypeOf(request.RequestHeaders)),
            ResponseHeaders = RedactEach(request.ResponseHeaders, RedactHeader),
            ResponseBody = RedactBody(request.ResponseBody, ContentTypeOf(request.ResponseHeaders)),
            Tag = RedactOptional(request.Tag),
        };
    }

    public CapturedStream Redact(CapturedStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return stream with
        {
            Url = RedactUrl(stream.Url),
            Metadata = new StreamMetadata(RedactEach(stream.Metadata.Properties, (name, value) =>
                IsSecretField(name, value) ? Hide(value, Mark) : RedactAny(value, null, 1))),
            Frames = stream.Frames?.Select(f => f with
            {
                TextPayload = RedactBody(f.TextPayload),
                BinaryPayload = f.BinaryPayload is null ? null : RedactBytes(f.BinaryPayload),
            }).ToList(),
            SamplePayloadPath = RedactOptional(stream.SamplePayloadPath),
            Tag = RedactOptional(stream.Tag),
        };
    }

    /// <summary>An endpoint as it is shown, with the captured requests that it stands for.</summary>
    internal sealed record Endpoint(EndpointGroup Group, IReadOnlyList<string> Originals, IReadOnlyList<CapturedRequest> Observed)
    {
        public string Signature => Group.Signature.Normalized;
    }

    /// <summary>
    /// The endpoints without secrets in their paths. The signature comes from the redacted URLs of the requests, so both
    /// always agree. Endpoints become one only when their paths differ in nothing but a hidden secret.
    /// </summary>
    internal IReadOnlyList<Endpoint> RedactEndpoints(IEnumerable<EndpointGroup> groups, IReadOnlyList<CapturedRequest> requests)
    {
        var bySignature = EndpointShape.GroupBySignature(requests);
        var parts = groups.SelectMany(group =>
        {
            var original = group.Signature.Normalized;
            var shown = bySignature[original].GroupBy(r => EndpointNormalizer.Normalize(r.HttpMethod, RedactUrl(r.Url)), StringComparer.Ordinal).ToList();
            return shown.Count == 0
                ? [(Shown: $"{group.Signature.Method} {RedactPath(group.Signature.NormalizedPath)}", Original: original, Group: group, Observed: new List<CapturedRequest>())]
                : shown.Select(s => (Shown: s.Key, Original: original, Group: shown.Count == 1 ? group : group with { ObservationCount = s.Count() }, Observed: s.ToList()));
        });
        return [.. parts.GroupBy(p => p.Shown, StringComparer.Ordinal).Select(same => new Endpoint(
            new EndpointGroup(
                same.First().Original == same.Key ? same.First().Group.Signature : SignatureOf(same.Key),
                same.Sum(p => p.Group.ObservationCount),
                same.Min(p => p.Group.FirstSeen),
                same.Max(p => p.Group.LastSeen)),
            [.. same.Select(p => p.Original).Distinct(StringComparer.Ordinal)],
            [.. same.SelectMany(p => p.Observed)]))];
    }

    private static EndpointSignature SignatureOf(string normalized) =>
        normalized.Split(' ', 2) is [var method, var path] ? EndpointSignature.FromRequest(method, path) : EndpointSignature.FromRequest("", normalized);

    /// <summary>
    /// A schema holds names and types only, except for the comments of a C# record, which quote captured values. A name is
    /// hidden only when it is itself a secret.
    /// </summary>
    public SchemaResult Redact(SchemaResult schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return new SchemaResult(
            RedactName(schema.JsonSchema),
            string.Join('\n', schema.CSharpRecord.Split('\n').Select(line => RedactRecordLine(line.TrimEnd('\r')) + (line.EndsWith('\r') ? "\r" : ""))),
            RedactName(schema.OpenApiFragment),
            [.. schema.Warnings.Select(RedactName)]);
    }

    /// <summary>
    /// A comment such as <c>// string (low confidence) — sample: "x"</c>. The inferrer cuts long samples, so a secret can
    /// have lost the form that it is known by. The word that was cut is hidden, whatever it is.
    /// </summary>
    private string RedactRecordLine(string line)
    {
        var comment = line.IndexOf(" // ", StringComparison.Ordinal);
        return comment < 0 ? RedactMember(line) : RedactMember(line[..comment]) + RedactText(CutWord().Replace(line[comment..], Mark + "..."));
    }

    /// <summary>The names in a C# record are changed keys: <c>my-key1</c> becomes <c>MyKey1</c>, so secrets are changed alike.</summary>
    private string RedactMember(string code) => RedactName(_members.Value.Replace(code, _ => UrlMark, inNames: true));

    public ProjectConfig Redact(ProjectConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config with
        {
            DisplayName = RedactText(config.DisplayName),
            EntryPoints = [.. config.EntryPoints.Select(e => e with { Url = RedactUrl(e.Url), Label = RedactText(e.Label) })],
            AuthMethod = RedactOptional(config.AuthMethod),
            FocusAreas = [.. config.FocusAreas.Select(RedactText)],
        };
    }

    /// <summary>Redacts a file of a project by what its name says it holds.</summary>
    public string RedactFile(string fileName, string content)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(content);
        if (Path.GetFileName(fileName).Equals(NativeKnowledge.BinariesFile, StringComparison.OrdinalIgnoreCase))
            content = RedactNamed(content);
        return Path.GetExtension(fileName).ToUpperInvariant() switch
        {
            ".JSON" or ".HAR" => RedactBody(content, "application/json"),
            ".CS" => RedactCode(content, isCSharp: true),
            ".HTML" => RedactBody(content, "text/html"),
            _ => RedactText(content),
        };
    }

    /// <summary>Removes only stored and learned secrets, from a document whose other content is already redacted.</summary>
    public string RemoveKnown(string document) => ReplaceKnown(document);

    [SuppressMessage("Design", "CA1054:URI-like parameters should not be strings", Justification = "Captured text, which may not be a valid URI.")]
    [SuppressMessage("Design", "CA1055:URI-like return values should not be strings", Justification = "Captured text, which may not be a valid URI.")]
    public string RedactUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return RedactUrl(url, 0);
    }

    /// <summary>
    /// Redacts a request body, response body or stream message. A body that is not text is replaced as a whole, because
    /// nothing can be found in it, and the replacement says so.
    /// </summary>
    [return: NotNullIfNotNull(nameof(body))]
    public string? RedactBody(string? body, string? contentType = null)
    {
        if (string.IsNullOrEmpty(body))
            return body;
        var redacted = RedactAny(body, contentType, 0);
        // A body that begins with "[" would be taken for JSON.
        return redacted.StartsWith("[REDACTED", StringComparison.Ordinal) && !body.StartsWith('[')
            ? HeadMark().Replace(redacted, "REDACTED", 1)
            : redacted;
    }

    /// <summary>Redacts text in which secrets are found by the names next to them: messages, Markdown, YAML.</summary>
    public string RedactText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return LooksLikeMarkup().IsMatch(text) ? RedactMarkup(HideInScript(text), isXml: false, 0) : RedactPlain(text, 0);
    }

    private string? RedactOptional(string? value) => value is null ? null : RedactAny(value, null, 1);

    private string RedactCode(string code, bool isCSharp) => SecretRedactor.RedactCode(ReplaceKnown(code), isCSharp);

    private byte[] RedactBytes(byte[] payload)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.UTF8.GetBytes($"REDACTED: binary content, {payload.Length} bytes, not searched for credentials");
        }
        return Encoding.UTF8.GetBytes(RedactBody(text));
    }

    // ── The format of a text ─────────────────────────────────────────────────

    /// <summary>Decides once what a text is, and hands it to one reader.</summary>
    private string RedactAny(string text, string? contentType, int depth)
    {
        if (_isForSettings && RedactConnection(text) is { } connection)
            return connection;
        // Too short for a known form, and without a sign that could stand between a name and a value.
        if (text.Length < 12 && contentType is null && text.AsSpan().IndexOfAny(Signs) < 0 && !IsBinary(text))
            return ReplaceKnown(text);
        if (depth > MaxDepth)
            return Mark;

        // SignalR ends each JSON message with this character.
        if (text.Contains('\u001e', StringComparison.Ordinal))
            return string.Join('\u001e', text.Split('\u001e').Select(part => RedactAny(part, contentType, depth + 1)));
        if (RedactJson(text, depth) is { } json)
            return json;

        var type = contentType ?? "";
        if (BinaryType().IsMatch(type) || IsBinary(text))
            return $"REDACTED: binary content, {text.Length} characters, not searched for credentials";
        if (type.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) ? DataLine().IsMatch(text) : EventStream().IsMatch(text))
            return RedactEvents(text, depth);
        if (MessageStart().IsMatch(text))
            return RedactMessage(text, depth);
        if (PartLineOf(text, type) is { } partLine)
            return RedactParts(text, partLine, depth);
        if (FormType().IsMatch(type) || Form().IsMatch(text))
            return RedactParameters(ReplaceKnown(HideInScript(text), UrlMark), depth);
        if (WholeUrl().IsMatch(text))
            return RedactUrl(text, depth);
        if (Escaped().IsMatch(text))
        {
            var decoded = Uri.UnescapeDataString(text);
            var redacted = decoded == text ? text : RedactAny(decoded, null, depth + 1);
            return redacted == decoded ? KnownForms.Replace(ReplaceKnown(text), Mark) : Uri.EscapeDataString(redacted);
        }
        // A script can have HTML in its texts.
        var isScript = type.Contains("script", StringComparison.OrdinalIgnoreCase);
        if (MarkupType().IsMatch(type) || (LooksLikeMarkup().IsMatch(text) && (!isScript || text.AsSpan().TrimStart().StartsWith("<"))))
            return RedactMarkup(isScript ? HideNamed(text) : HideInScript(text), isXml: type.Contains("xml", StringComparison.OrdinalIgnoreCase) && !type.Contains("html", StringComparison.OrdinalIgnoreCase), depth);
        return RedactPlain(text, depth, isScript);
    }

    private static readonly SearchValues<char> Signs = SearchValues.Create("=:<\"%&{[|/");

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static bool IsBinary(string text) =>
        text.AsSpan().IndexOfAny(ControlCharacters) >= 0 || text.AsSpan().Count('\uFFFD') * 50 > text.Length;

    private static readonly SearchValues<char> ControlCharacters =
        SearchValues.Create([.. Enumerable.Range(0, ' ').Select(c => (char)c).Except(['\t', '\r', '\n', '\f', '\u001b'])]);

    // ── Headers and names ────────────────────────────────────────────────────

    private string RedactHeader(string name, string value)
    {
        if (HeaderRedactor.IsSecret(name, value))
        {
            LearnHeader(name, value);
            return HeaderMark;
        }
        // Browsers cannot set headers on a WebSocket, so some applications send the token as a protocol.
        if (name.Equals("Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase))
            return string.Join(", ", value.Split(',', StringSplitOptions.TrimEntries).Select(p => p.Length >= 16 && SecretValues.LooksRandom(p) ? Hide(p, HeaderMark) : RedactAny(p, null, 1)));
        // "json" can be a stored secret, and still be a part of this type.
        return name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) || name.Equals("Accept", StringComparison.OrdinalIgnoreCase)
            ? RedactName(value)
            : RedactAny(value, null, 1);
    }

    private void LearnHeader(string name, string value)
    {
        if (!_isLearning)
            return;
        if (SecretNames.Of(name) == NameKind.Cookie)
        {
            var pairs = value.Split(';', StringSplitOptions.TrimEntries);
            // After the first pair, Set-Cookie has attributes such as Path.
            foreach (var pair in name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ? pairs[..1] : pairs)
                Learn(pair[(pair.IndexOf('=', StringComparison.Ordinal) + 1)..].Trim('"'));
        }
        else
        {
            Learn(value[(value.IndexOf(' ', StringComparison.Ordinal) + 1)..]);
        }
    }

    private Dictionary<string, string> RedactEach(Dictionary<string, string> fields, Func<string, string, string> redact)
    {
        var result = new Dictionary<string, string>(fields.Comparer);
        foreach (var (name, value) in fields)
            result[RedactName(name)] = redact(name, value); // Two names that were secrets can become the same.
        return result;
    }

    private static string? ContentTypeOf(Dictionary<string, string> headers) =>
        headers.FirstOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>A name is only changed when it is itself a secret.</summary>
    private string RedactName(string name) => KnownForms.Replace(_known.Value.Replace(name, _ => UrlMark, inNames: true), UrlMark);

    // ── Hiding ───────────────────────────────────────────────────────────────

    private string ReplaceKnown(string text, string? mark = null) =>
        _known.Value.Replace(text, name => mark ?? (name.Length == 0 ? Mark : $"[REDACTED:{name}]"));

    /// <param name="value">The secret.</param>
    /// <param name="mark">What is written in its place.</param>
    /// <param name="isConnection">Whether its name says that it is a connection string.</param>
    private string Hide(string value, string mark, bool isConnection = false)
    {
        Learn(value);
        if (!_isForSettings)
            return mark;
        return (isConnection ? RedactConnectionValue(value) : null) ?? SecretRedactor.MarkLines(value, mark);
    }

    /// <summary>Remembers a secret in the form that it has here and without URL escapes.</summary>
    private void Learn(string value)
    {
        if (!_isLearning || value.Length > 3 * 8192)
            return;
        var decoded = value.Contains('%', StringComparison.Ordinal) ? Uri.UnescapeDataString(value) : value;
        foreach (var form in decoded == value ? [value] : (string[])[value, decoded])
        {
            if (!SecretValues.CanBeLearned(form))
                continue;
            lock (_learned)
                _learned.Add(form);
        }
    }

    // ── Patterns: repetitions are bounded or cannot start again, because the text is untrusted ─────────────────────

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

    /// <summary>Reports about native code explain the mark in a sentence, which is not a hidden value.</summary>
    [GeneratedRegex(@"(?<!replaced with `\[)REDACTED|" + ServerMark, Options)]
    private static partial Regex AnyMark();

    [GeneratedRegex(@"^\[REDACTED[^\]]*\]", Options)]
    private static partial Regex HeadMark();

    [GeneratedRegex(@"^[^=&\s""'<>{}:/]{1,100}=(?!=|$)[^&\s]*(?>&[^=&\s]{1,100}=[^&\s]*)*$", Options)]
    private static partial Regex Form();

    [GeneratedRegex("^application/x-www-form-urlencoded", Options | RegexOptions.IgnoreCase)]
    private static partial Regex FormType();

    [GeneratedRegex(@"^(?:image/(?!svg)|audio/(?!.*mpegurl)|video/|font/|application/(?:octet-stream|pdf|zip|wasm|(?:x-|vnd\.google\.)?protobuf|grpc))", Options | RegexOptions.IgnoreCase)]
    private static partial Regex BinaryType();

    [GeneratedRegex("[/+](?:html|xml)", Options | RegexOptions.IgnoreCase)]
    private static partial Regex MarkupType();

    [GeneratedRegex(@"^\s*<[A-Za-z!?]|</[A-Za-z][A-Za-z0-9:_-]{0,60}>|<(?:input|meta)\s", Options | RegexOptions.IgnoreCase)]
    private static partial Regex LooksLikeMarkup();

    [GeneratedRegex(@"^\uFEFF?\s*(?:(?:id|retry)?:[^\r\n]{0,1000}[\r\n]+){0,50}(?:data|event):", Options)]
    private static partial Regex EventStream();

    [GeneratedRegex(@"(?:^|[\r\n])\uFEFF?data:", Options)]
    private static partial Regex DataLine();

    [GeneratedRegex(@"^(?:[A-Z]{3,20} [^\s]{1,8000} (?:HTTP|SIP)/[0-9]|(?:HTTP|SIP)/[0-9.]{1,5} [0-9]{3})", Options)]
    private static partial Regex MessageStart();

    [GeneratedRegex(@"^\s*(?<line>--[^\r\n]{1,200})\r?\n(?:[A-Za-z0-9\-]{1,60}:[^\r\n]{0,1000}\r?\n){0,20}?Content-", Options | RegexOptions.IgnoreCase)]
    private static partial Regex PartStart();

    [GeneratedRegex(@"^(?:[A-Za-z][A-Za-z0-9+.\-]{0,20}://|/)[^\s""'<>]*$", Options)]
    private static partial Regex WholeUrl();

    /// <summary>One word with URL escapes, and with nothing that another reader could use.</summary>
    [GeneratedRegex(@"^(?=[^%]*%[0-9A-Fa-f]{2})[^\s=:?&{}""'<>]+$", Options)]
    private static partial Regex Escaped();

    [GeneratedRegex(@"[^\s""]+\.\.\.(?=""?$)", Options)]
    private static partial Regex CutWord();
}
