using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using Iaet.Core.Abstractions;
using Iaet.Core.Models;
using Iaet.Core.Utilities;
using Iaet.Export.Generators;

namespace Iaet.Export;

/// <summary>
/// Hides credentials in captured traffic and in files made from it, before they leave IAET. The catalog keeps the real
/// values, because replay needs them.
/// <para>
/// A value is hidden when it is stored with <c>iaet secrets set</c>, when its name says that it is a secret, when it has
/// a known form such as a JWT, or when it was hidden for one of these reasons elsewhere in the same session. Names,
/// structure and JSON types stay. A secret without a telling name or form is not found, and personal data is not
/// looked for.
/// </para>
/// </summary>
public sealed partial class TrafficRedactor
{
    private const string Mark = "[REDACTED]";

    /// <summary>For URLs, where brackets are not allowed. <see cref="SecretRedactor"/> leaves it alone, as the name of a value.</summary>
    internal const string UrlMark = "REDACTED_SECRET";

    private const string HeaderMark = "<REDACTED>";

    private readonly IReadOnlyCollection<KeyValuePair<string, string>> _stored;
    private readonly KnownSecrets _known;
    private readonly HashSet<string>? _found;

    /// <param name="storedSecrets">Names and values of secrets that are removed wherever they are.</param>
    public TrafficRedactor(IEnumerable<KeyValuePair<string, string>>? storedSecrets = null)
    {
        _stored = [.. storedSecrets ?? []];
        _known = new KnownSecrets(_stored);
    }

    private TrafficRedactor(IReadOnlyCollection<KeyValuePair<string, string>> stored, KnownSecrets known, HashSet<string>? found)
    {
        _stored = stored;
        _known = known;
        _found = found;
    }

    /// <summary>
    /// A redactor that removes the stored secrets of all projects. A session does not say which project it belongs to,
    /// and a secret of another project must not be exported either.
    /// </summary>
    public static async Task<TrafficRedactor> CreateAsync(ISecretsStore? secrets, IProjectStore? projects, CancellationToken ct = default)
    {
        var stored = new List<KeyValuePair<string, string>>();
        var root = Path.GetDirectoryName(projects?.GetProjectDirectory("_"));
        if (secrets is not null && Directory.Exists(root))
        {
            foreach (var project in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
                stored.AddRange(await secrets.ListAsync(Path.GetFileName(project), ct).ConfigureAwait(false));
        }
        return new TrafficRedactor(stored);
    }

    /// <summary>Stored secrets that are too short to be looked for.</summary>
    public int IgnoredSecrets => _stored.Count(s => !KnownSecrets.IsLongEnough(s.Value));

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

        var found = new HashSet<string>(StringComparer.Ordinal);
        var learner = new TrafficRedactor(_stored, _known, found);
        Parallel.ForEach(requests, request => learner.Redact(request)); // A session can have a hundred megabytes.
        foreach (var stream in streams)
            learner.Redact(stream);
        return new TrafficRedactor(_stored, new KnownSecrets(_stored.Concat(found.Select(v => KeyValuePair.Create("", v)))), found: null);
    }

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
            RequestHeaders = RedactHeaders(request.RequestHeaders),
            RequestBody = RedactBody(request.RequestBody, ContentTypeOf(request.RequestHeaders)),
            ResponseHeaders = RedactHeaders(request.ResponseHeaders),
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
            Metadata = new StreamMetadata(RedactFields(stream.Metadata.Properties)),
            Frames = stream.Frames?.Select(f => f with
            {
                TextPayload = RedactBody(f.TextPayload),
                BinaryPayload = f.BinaryPayload is null ? null : RedactBytes(f.BinaryPayload),
            }).ToList(),
            SamplePayloadPath = RedactOptional(stream.SamplePayloadPath),
            Tag = RedactOptional(stream.Tag),
        };
    }

    /// <summary>Endpoints whose paths differ only in a secret become one.</summary>
    public IReadOnlyList<EndpointGroup> Redact(IEnumerable<EndpointGroup> groups) =>
        [.. groups.GroupBy(g => Redact(g.Signature)).Select(same => new EndpointGroup(
            same.Key,
            same.Sum(g => g.ObservationCount),
            same.Min(g => g.FirstSeen),
            same.Max(g => g.LastSeen)))];

    public EndpointSignature Redact(EndpointSignature signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var path = RedactPath(signature.NormalizedPath);
        return path == signature.NormalizedPath ? signature : EndpointSignature.FromRequest(signature.Method, path);
    }

    /// <summary>A schema holds names and types only, except for the comments of a C# record, which quote captured values.</summary>
    public SchemaResult Redact(SchemaResult schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return new SchemaResult(
            RedactCode(schema.JsonSchema),
            string.Join('\n', schema.CSharpRecord.Split('\n').Select(line => RedactSampleComment(line) + (line.EndsWith('\r') ? "\r" : ""))),
            RedactCode(schema.OpenApiFragment),
            [.. schema.Warnings.Select(RedactText)]);
    }

    public ReplayResult Redact(ReplayResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result with
        {
            ResponseBody = RedactBody(result.ResponseBody),
            Diffs = [.. result.Diffs.Select(d => new FieldDiff(
                d.Path, RedactDifference(d.Path, d.Expected), RedactDifference(d.Path, d.Actual)))],
        };
    }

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
        return Path.GetExtension(fileName).ToUpperInvariant() switch
        {
            ".JSON" or ".HAR" => RedactBody(content, "application/json"),
            ".CS" => RedactCode(content),
            _ => RedactText(content),
        };
    }

    /// <summary>Removes only stored secrets, from a document whose other content is already redacted.</summary>
    public string RemoveStored(string document) => ReplaceKnown(document, NamedMark);

    // ── Headers ──────────────────────────────────────────────────────────────

    private Dictionary<string, string> RedactHeaders(Dictionary<string, string> headers) =>
        RedactEach(headers, RedactHeader);

    private string RedactHeader(string name, string value)
    {
        var redacted = HeaderRedactor.RedactHeaderValue(name, value);
        if (redacted != value)
        {
            LearnHeader(name, value);
            return redacted;
        }
        // Browsers cannot set headers on a WebSocket, so some applications send the token as a protocol.
        if (name.Equals("Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase))
            return string.Join(", ", value.Split(',', StringSplitOptions.TrimEntries).Select(p => p.Length >= 16 && LooksGenerated(p) ? Hide(p, HeaderMark) : RedactValue(p)));
        return IsUnsureSecret(SecretNames.Of(name), value) ? Hide(value, HeaderMark) : RedactValue(value);
    }

    private void LearnHeader(string name, string value)
    {
        if (_found is null)
            return;
        if (SecretNames.Of(name) == NameKind.Cookie)
        {
            foreach (var pair in value.Split(';', StringSplitOptions.TrimEntries))
                Learn(pair[(pair.IndexOf('=', StringComparison.Ordinal) + 1)..]);
        }
        else
        {
            Learn(value[(value.IndexOf(' ', StringComparison.Ordinal) + 1)..]);
        }
    }

    private Dictionary<string, string> RedactFields(Dictionary<string, string> fields) =>
        RedactEach(fields, RedactField);

    private Dictionary<string, string> RedactEach(Dictionary<string, string> fields, Func<string, string, string> redact)
    {
        var result = new Dictionary<string, string>(fields.Comparer);
        foreach (var (name, value) in fields)
            result[RedactName(name)] = redact(name, value); // Two names that were secrets can become the same.
        return result;
    }

    private string RedactField(string name, string value) =>
        IsSecretValue(SecretNames.Of(name), value) ? Hide(value, Mark) : RedactValue(value);

    private static string? ContentTypeOf(Dictionary<string, string> headers) =>
        headers.FirstOrDefault(h => h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;

    // ── URLs ─────────────────────────────────────────────────────────────────

    /// <summary>Hides user info, and secrets in the path, the query and the fragment. The rest stays as it is.</summary>
    [SuppressMessage("Design", "CA1054:URI-like parameters should not be strings", Justification = "Captured text, which may not be a valid URI.")]
    [SuppressMessage("Design", "CA1055:URI-like return values should not be strings", Justification = "Captured text, which may not be a valid URI.")]
    public string RedactUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);

        var fragmentAt = url.IndexOf('#', StringComparison.Ordinal);
        var fragment = fragmentAt < 0 ? "" : url[(fragmentAt + 1)..];
        var rest = fragmentAt < 0 ? url : url[..fragmentAt];
        var queryAt = rest.IndexOf('?', StringComparison.Ordinal);
        var query = queryAt < 0 ? "" : rest[(queryAt + 1)..];
        rest = queryAt < 0 ? rest : rest[..queryAt];

        var schemeEnd = rest.IndexOf("://", StringComparison.Ordinal);
        var pathAt = schemeEnd < 0 ? 0 : rest.IndexOf('/', schemeEnd + 3);
        var origin = pathAt < 0 ? rest : rest[..pathAt];
        if (schemeEnd >= 0 && origin.LastIndexOf('@') is var at && at > schemeEnd)
        {
            Learn(Uri.UnescapeDataString(origin[(origin.IndexOf(':', schemeEnd + 3) is var colon && colon > 0 && colon < at ? colon + 1 : schemeEnd + 3)..at]));
            origin = string.Concat(origin.AsSpan(0, schemeEnd + 3), UrlMark, origin.AsSpan(at));
        }

        var result = new StringBuilder(origin);
        if (pathAt >= 0)
            result.Append(RedactPath(rest[pathAt..]));
        if (queryAt >= 0)
            result.Append('?').Append(RedactParameters(query));
        if (fragmentAt >= 0)
            result.Append('#').Append(RedactFragment(fragment));
        return ReplaceKnown(result.ToString(), _ => UrlMark);
    }

    /// <summary>A fragment can be a route with parameters, or parameters only, as when a sign-in returns a token.</summary>
    private string RedactFragment(string fragment)
    {
        var queryAt = fragment.IndexOf('?', StringComparison.Ordinal);
        if (queryAt >= 0)
            return RedactPath(fragment[..queryAt]) + "?" + RedactParameters(fragment[(queryAt + 1)..]);
        return fragment.Contains('=', StringComparison.Ordinal) ? RedactParameters(fragment) : RedactPath(fragment);
    }

    private string RedactPath(string path)
    {
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = Uri.UnescapeDataString(segments[i]);
            if (segment.Length < KnownSecrets.MinLength || !IsSecretSegment(segment, i > 0 ? segments[i - 1] : ""))
                continue;
            Learn(segment);
            // An id stays an id, because the endpoint of a request is found by the ids in its path.
            segments[i] = IdSegment().IsMatch(segment) ? HexDigit().Replace(segment, "0") : UrlMark;
        }
        return string.Join('/', segments);
    }

    private bool IsSecretSegment(string segment, string before)
    {
        if (segment == UrlMark || segment[0] == '{')
            return false;
        if (ReplaceKnown(segment, _ => Mark) != segment || SecretRedactor.Redact(segment) != segment || LongToken().IsMatch(segment))
            return true;
        return segment.Length >= 16 && SecretParent().IsMatch(before) && segment.Any(char.IsDigit) && !segment.Any(char.IsWhiteSpace) && !FileName().IsMatch(segment);
    }

    /// <summary>Parameters of a query or a form. Names, order and separators stay.</summary>
    private string RedactParameters(string parameters) =>
        Parameter().Replace(parameters, m =>
        {
            var value = Decode(m.Groups["value"].Value);
            if (!m.Groups["name"].Success)
                return IsSecretSegment(value.PadRight(1), "") ? Hide(value, UrlMark) : m.Value;

            var name = Decode(m.Groups["name"].Value);
            if (IsSecretValue(SecretNames.Of(name, isParameter: true), value))
                return $"{m.Groups["name"].Value}={Hide(value, UrlMark)}";
            var redacted = RedactValue(value);
            return redacted == value ? m.Value : $"{m.Groups["name"].Value}={Uri.EscapeDataString(redacted)}";
        });

    private static string Decode(string parameter) => Uri.UnescapeDataString(parameter.Replace('+', ' '));

    // ── Bodies ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Redacts a request body, response body or stream message. A body that is not text is replaced as a whole, because
    /// nothing can be found in it, and the replacement says so.
    /// </summary>
    [return: NotNullIfNotNull(nameof(body))]
    public string? RedactBody(string? body, string? contentType = null)
    {
        if (string.IsNullOrEmpty(body))
            return body;

        // SignalR ends each JSON message with this character.
        if (body.Contains('\u001e', StringComparison.Ordinal))
            return string.Join('\u001e', body.Split('\u001e').Select(part => RedactBody(part, contentType)));

        if (RedactJson(body) is { } json)
            return json;
        if (BinaryType().IsMatch(contentType ?? "") || IsBinary(body))
            return $"REDACTED: binary content, {body.Length} characters, not searched for credentials";

        var redacted = FormType().IsMatch(contentType ?? "") || Form().IsMatch(body) ? RedactParameters(body) : RedactText(body);
        // A body that begins with "[" would be taken for JSON.
        return redacted.StartsWith("[REDACTED", StringComparison.Ordinal) && !body.StartsWith('[')
            ? HeadMark().Replace(redacted, "REDACTED", 1)
            : redacted;
    }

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

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static bool IsBinary(string text) =>
        text.Any(c => c < ' ' && c is not ('\t' or '\r' or '\n' or '\f' or '\u001b')) || text.Count(c => c == '\uFFFD') * 50 > text.Length;

    /// <summary>The value of one field, which can itself be JSON or a URL.</summary>
    private string RedactValue(string value)
    {
        if (value.Length == 0)
            return value;
        // Nothing that is found by its form is this short, and a name needs a separator.
        if (value.Length < 16 && value.AsSpan().IndexOfAny("=:<\"") < 0)
            return ReplaceKnown(value, NamedMark);
        if (value.TrimStart() is ['{' or '[', ..] && RedactJson(value) is { } json)
            return json;
        return WholeUrl().IsMatch(value) ? RedactUrl(value) : RedactText(value);
    }

    private string? RedactOptional(string? value) => value is null ? null : RedactText(value);

    /// <summary>Redacts text in which secrets are found by the names next to them: messages, HTML, Markdown, YAML.</summary>
    public string RedactText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        text = ReplaceKnown(text, NamedMark);
        text = FormPart().Replace(text, m => HidePart(m, SecretNames.Of(m.Groups["name"].Value, isParameter: true), Mark));
        text = HeaderLine().Replace(text, m =>
            m.Groups["cookie"].Success && !m.Groups["value"].Value.Contains('=', StringComparison.Ordinal) ? m.Value : HidePart(m, NameKind.Secret, Mark));
        text = Line().Replace(text, m => m.Groups["value"].Value.Contains(' ', StringComparison.Ordinal) ? m.Value : HidePart(m, SecretNames.Of(m.Groups["name"].Value), Mark));
        text = HtmlTag().Replace(text, RedactTag);
        text = UrlInText().Replace(text, m => RedactUrl(m.Value));
        text = QuotedPair().Replace(text, m => HidePart(m, SecretNames.Of(m.Groups["name"].Value), m.Groups["number"].Success ? "0" : Mark));
        text = Assignment().Replace(text, m => Call().IsMatch(m.Groups["value"].Value) ? m.Value : HidePart(m, SecretNames.Of(m.Groups["name"].Value, isParameter: true), Mark));
        text = MediaKey().Replace(text, Mark);
        return SecretRedactor.Redact(text);
    }

    private string RedactCode(string code) => SecretRedactor.RedactCode(ReplaceKnown(code, NamedMark));

    private string RedactTag(Match tag)
    {
        var name = TagName().Match(tag.Value).Groups["name"].Value;
        var isPassword = PasswordInput().IsMatch(tag.Value);
        return isPassword || SecretNames.Of(name, isParameter: true) is not NameKind.Ordinary
            ? TagValue().Replace(tag.Value, m => HidePart(m, isPassword ? NameKind.Secret : SecretNames.Of(name, isParameter: true), Mark))
            : tag.Value;
    }

    /// <summary>
    /// A comment such as <c>// string (low confidence) — sample: "x"</c>. The inferrer cuts long samples, so a secret can
    /// have lost the form that it is known by. The word that was cut is hidden, whatever it is.
    /// </summary>
    private string RedactSampleComment(string line)
    {
        line = RedactCode(line.TrimEnd('\r'));
        var comment = line.IndexOf(" // ", StringComparison.Ordinal);
        return comment < 0 ? line : line[..comment] + RedactText(CutWord().Replace(line[comment..], Mark + "..."));
    }

    private string? RedactDifference(string path, string? value)
    {
        if (value is null)
            return null;
        var name = path[(path.LastIndexOf('.') + 1)..];
        return IsSecretValue(SecretNames.Of(name), value.Trim('"')) ? Mark : RedactBody(value);
    }

    // ── Decisions ────────────────────────────────────────────────────────────

    private static bool IsSecretValue(NameKind kind, string value) => kind switch
    {
        NameKind.Secret => !IsEmptyOrHidden(value),
        NameKind.Cookie => value.Contains('=', StringComparison.Ordinal) || LooksGenerated(value),
        _ => IsUnsureSecret(kind, value),
    };

    private static bool IsUnsureSecret(NameKind kind, string value) => kind switch
    {
        NameKind.Unsure => LooksGenerated(value),
        NameKind.Unlikely => value.Length >= 16 && LooksGenerated(value) && value.Any(char.IsUpper) && value.Any(char.IsLower) && value.Any(char.IsDigit),
        _ => false,
    };

    private static bool LooksGenerated(string value) =>
        value.Length >= 8 && !IsEmptyOrHidden(value) && !value.Any(char.IsWhiteSpace)
        && value.Any(char.IsLetterOrDigit)
        && (value.Any(char.IsDigit) || (value.Length >= 12 && value.Any(char.IsUpper) && value.Any(char.IsLower)));

    private static bool IsEmptyOrHidden(string value) =>
        string.IsNullOrWhiteSpace(value) || value == UrlMark || NoValue().IsMatch(value);

    /// <summary>A name is only changed when it is itself a secret.</summary>
    private string RedactName(string name)
    {
        var redacted = ReplaceKnown(name, NamedMark);
        return name.Length < 16 ? redacted : SecretRedactor.Redact(redacted);
    }

    private string ReplaceKnown(string text, Func<string, string> mark) => _known.Replace(text, mark);

    private static string NamedMark(string name) => name.Length == 0 ? Mark : $"[REDACTED:{name}]";

    private string Hide(string value, string mark)
    {
        Learn(value);
        return mark;
    }

    private string HidePart(Match match, NameKind kind, string mark)
    {
        var value = match.Groups["value"];
        if (!IsSecretValue(kind, value.Value))
            return match.Value;
        Learn(value.Value);
        var start = value.Index - match.Index;
        return string.Concat(match.ValueSpan[..start], mark, match.ValueSpan[(start + value.Length)..]);
    }

    /// <summary>Only what looks generated, so that a password such as "password" does not disappear from all texts.</summary>
    private void Learn(string value)
    {
        if (_found is not null && value.Length is >= 12 and <= 8192 && value.Any(char.IsDigit) && value.Any(char.IsLetter) && !value.Any(char.IsWhiteSpace))
        {
            lock (_found)
                _found.Add(value);
        }
    }

    // ── Patterns: repetitions are bounded or atomic, because the text is untrusted ──────────────────────────────────

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

    [GeneratedRegex("REDACTED", Options)]
    private static partial Regex AnyMark();

    [GeneratedRegex(@"^\[REDACTED[^\]]*\]", Options)]
    private static partial Regex HeadMark();

    /// <summary>The same ids that <see cref="EndpointSignature"/> replaces with <c>{id}</c>.</summary>
    [GeneratedRegex(@"^(\d+|[0-9a-f]{8,}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex IdSegment();

    [GeneratedRegex("[0-9A-Fa-f]", Options)]
    private static partial Regex HexDigit();

    /// <summary>32 characters or more with both cases and digits, and not a file name. Hex hashes and GUIDs are ids.</summary>
    [GeneratedRegex(@"^(?=[^A-Z]*[A-Z])(?=[^a-z]*[a-z])(?=[^0-9]*[0-9][^0-9]*[0-9])(?!.*\.[a-z0-9]{1,5}$)[A-Za-z0-9_\-.~+=:]{32,}$", Options)]
    private static partial Regex LongToken();

    [GeneratedRegex("token|reset|verif|confirm|invit|activat|magic|unsubscribe|secret|password|key|hook", Options | RegexOptions.IgnoreCase)]
    private static partial Regex SecretParent();

    [GeneratedRegex(@"\.[A-Za-z][A-Za-z0-9]{0,4}$", Options)]
    private static partial Regex FileName();

    [GeneratedRegex(@"(?<=^|[&;])(?:(?<name>[^=&;]*)=)?(?<value>[^&;]+)", Options)]
    private static partial Regex Parameter();

    [GeneratedRegex(@"^[^=&\s""'<>{}:/]{1,100}=[^&\s]*(?>&[^=&\s]{1,100}=[^&\s]*)*$", Options)]
    private static partial Regex Form();

    [GeneratedRegex("^application/x-www-form-urlencoded", Options | RegexOptions.IgnoreCase)]
    private static partial Regex FormType();

    [GeneratedRegex(@"^(?:image/(?!svg)|audio/(?!.*mpegurl)|video/|font/|application/(?:octet-stream|pdf|zip|wasm|(?:x-|vnd\.google\.)?protobuf|grpc))", Options | RegexOptions.IgnoreCase)]
    private static partial Regex BinaryType();

    [GeneratedRegex(@"^(?:[A-Za-z][A-Za-z0-9+.\-]{1,20}://|/)[^\s""'<>]*$", Options)]
    private static partial Regex WholeUrl();

    [GeneratedRegex(@"(?<![A-Za-z0-9+.\-])[A-Za-z][A-Za-z0-9+.\-]{1,20}://[^\s""'<>\\`|)\]]+", Options)]
    private static partial Regex UrlInText();

    /// <summary>A header in a SIP message or in a report. The whole line is hidden, because a scheme has several parts.</summary>
    [GeneratedRegex(@"^[ \t>*`\-]{0,40}(?:(?:Proxy-)?Authorization|(?<cookie>(?:Set-)?Cookie))[*`]{0,3}:[ \t]{0,10}(?<value>[^\r\n`]+)", Options | RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex HeaderLine();

    /// <summary>A line such as a list item of a report or a YAML field.</summary>
    [GeneratedRegex(@"^[ \t>*`\-]{0,40}(?<name>[A-Za-z][A-Za-z0-9_\-]{0,80})[*`""]{0,3}:[ \t]{1,10}[""'`]?(?<value>[^\r\n`""']+)", Options | RegexOptions.Multiline)]
    private static partial Regex Line();

    [GeneratedRegex(@"""(?<name>(?>(?:[^""\\\r\n]|\\.){1,100}))""\s{0,10}:\s{0,10}(?:""(?<value>(?>(?:[^""\\]|\\.)*))""?|(?<number>(?<value>-?[0-9][0-9.eE+\-]*)))", Options)]
    private static partial Regex QuotedPair();

    [GeneratedRegex(@"(?<![\w.\-\[\]])(?<name>[A-Za-z_][\w.\-\[\]]{0,80})\s{0,5}=\s{0,5}[""']?(?<value>[^\s""'&;,<>=][^\s""'&;,<>]*)", Options)]
    private static partial Regex Assignment();

    [GeneratedRegex(@"^[\w.$]+\(", Options)]
    private static partial Regex Call();

    /// <summary>One field of a multipart form.</summary>
    [GeneratedRegex(@"name=""(?<name>[^""\r\n]{1,100})""[^\r\n]{0,300}(?:\r?\n[^\r\n]{1,300}){0,5}\r?\n\r?\n(?<value>[^\r\n]+)", Options)]
    private static partial Regex FormPart();

    [GeneratedRegex(@"<(?:input|meta)\s[^<>]{0,4000}>", Options | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\s(?:name|id|property)\s{0,3}=\s{0,3}[""']?(?<name>[^""'\s>]{1,100})", Options | RegexOptions.IgnoreCase)]
    private static partial Regex TagName();

    [GeneratedRegex(@"\s(?:value|content)\s{0,3}=\s{0,3}(?:""(?<value>[^""]*)""|'(?<value>[^']*)'|(?<value>[^\s""'>]+))", Options | RegexOptions.IgnoreCase)]
    private static partial Regex TagValue();

    [GeneratedRegex(@"\stype\s{0,3}=\s{0,3}[""']?password", Options | RegexOptions.IgnoreCase)]
    private static partial Regex PasswordInput();

    /// <summary>The key of an SRTP stream in SDP.</summary>
    [GeneratedRegex(@"(?<=\binline:)[A-Za-z0-9+/=]{20,}", Options)]
    private static partial Regex MediaKey();

    [GeneratedRegex(@"[^\s""]+\.\.\.(?=""?$)", Options)]
    private static partial Regex CutWord();

    [GeneratedRegex(@"^(?:\[REDACTED[^\]]*\]|<REDACTED[^>]*>|null|none|true|false|required|optional|string|\*+)$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex NoValue();
}
