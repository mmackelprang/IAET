using System.Text;
using System.Text.RegularExpressions;
using Iaet.Core.Utilities;

namespace Iaet.Export;

public sealed partial class TrafficRedactor
{
    /// <summary>Hides user info, secrets in the path, the query and the fragment, and known secrets in the name of the server.</summary>
    private string RedactUrl(string url, int depth)
    {
        if (depth > MaxDepth)
            return UrlMark;

        // The form of some tokens includes the server, so the complete URL is searched before it is taken apart.
        url = KnownForms.Replace(url, UrlMark);
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        var origin = "";
        var tail = url;
        if (schemeEnd >= 0)
        {
            var serverAt = schemeEnd + 3;
            origin = url[..serverAt];
            if (ServerAddress.FindUserEnd(url, serverAt) is var userEnd and >= 0)
            {
                var user = url[serverAt..userEnd];
                Learn(user[(user.IndexOf(':', StringComparison.Ordinal) + 1)..]);
                origin += UrlMark + "@";
                serverAt = userEnd + 1;
            }
            var tailAt = url.AsSpan(serverAt).IndexOfAny("/?#;") is var at and >= 0 ? serverAt + at : url.Length;
            origin += RedactServer(url[serverAt..tailAt]);
            tail = url[tailAt..];
            // sqlserver://db.test;user=sa;password=x
            if (tail.StartsWith(';'))
                return $"{origin};{RedactParameters(ReplaceKnown(tail[1..], UrlMark), depth)}";
        }

        var fragmentAt = tail.IndexOf('#', StringComparison.Ordinal);
        var fragment = fragmentAt < 0 ? null : tail[(fragmentAt + 1)..];
        tail = fragmentAt < 0 ? tail : tail[..fragmentAt];
        var queryAt = tail.IndexOf('?', StringComparison.Ordinal);

        var result = new StringBuilder(origin).Append(RedactPath(queryAt < 0 ? tail : tail[..queryAt], depth));
        if (queryAt >= 0)
            result.Append('?').Append(RedactParameters(ReplaceKnown(tail[(queryAt + 1)..], UrlMark), depth));
        if (fragment is not null)
            result.Append('#').Append(RedactFragment(fragment, depth));
        return result.ToString();
    }

    /// <summary>Only stored and learned secrets are hidden in the name of a server, with a mark that can be a part of one.</summary>
    private string RedactServer(string server)
    {
        var redacted = _known.Value.Replace(server, _ => ServerMark, inNames: true);
#pragma warning disable CA1308 // Servers are written in lower case.
        if (redacted == server && server.ToLowerInvariant() is var lower && lower != server)
            redacted = _known.Value.Replace(lower, _ => ServerMark, inNames: true) is var hidden && hidden != lower ? hidden : server;
#pragma warning restore CA1308
        // A caller has already searched the text around the URL, or it has a known form.
        return redacted.Replace(UrlMark, ServerMark, StringComparison.Ordinal);
    }

    /// <summary>A fragment can be a route with parameters, or parameters only, as when a sign-in returns a token.</summary>
    private string RedactFragment(string fragment, int depth)
    {
        var queryAt = fragment.IndexOf('?', StringComparison.Ordinal);
        if (queryAt >= 0)
            return RedactPath(fragment[..queryAt], depth) + "?" + RedactParameters(ReplaceKnown(fragment[(queryAt + 1)..], UrlMark), depth);
        return fragment.Contains('=', StringComparison.Ordinal) ? RedactParameters(ReplaceKnown(fragment, UrlMark), depth) : RedactPath(fragment, depth);
    }

    private string RedactPath(string path, int depth = 0)
    {
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            // Parameters of a path, as in /shop;jsessionid=x
            var parameters = segments[i].IndexOf(';', StringComparison.Ordinal);
            var rest = parameters < 0 ? "" : ";" + RedactParameters(segments[i][(parameters + 1)..], depth);
            var raw = parameters < 0 ? segments[i] : segments[i][..parameters];
            var segment = Uri.UnescapeDataString(raw);
            if (segment.Length >= KnownSecrets.MinLength && IsSecretSegment(segment, i > 0 ? segments[i - 1] : ""))
            {
                Learn(segment);
                // An id stays an id, because it does not make another endpoint.
                raw = IdSegment().IsMatch(segment) ? HexDigit().Replace(segment, "0") : UrlMark;
            }
            else if (raw.Contains('=', StringComparison.Ordinal)) // /files/token=x/list
            {
                raw = RedactParameter(raw, depth);
            }
            segments[i] = raw + rest;
        }
        // Afterwards for the whole path, because a stored secret can have a "/".
        return ReplaceKnown(string.Join('/', segments), UrlMark);
    }

    private bool IsSecretSegment(string segment, string before)
    {
        if (segment.StartsWith('{') || SecretValues.IsNoValue(segment))
            return false;
        return segment.Contains(UrlMark, StringComparison.Ordinal)
            || ReplaceKnown(segment) != segment
            || SecretValues.IsLongRandom(segment)
            || (SecretNames.IsSecretParent(before) && SecretValues.IsPathCode(segment))
            || (segment.Length >= 16 && SecretNames.IsPossibleParent(before) && SecretValues.LooksRandom(segment));
    }

    /// <summary>
    /// Parameters of a query or a form. Names, order and separators stay. A ";" separates only when a name follows, and
    /// never after the name of a secret, because it can be a part of a password.
    /// </summary>
    private string RedactParameters(string parameters, int depth)
    {
        var pairs = parameters.Split('&');
        for (var i = 0; i < pairs.Length; i++)
        {
            var name = pairs[i].Split('=', 2)[0];
            if (!pairs[i].Contains(';', StringComparison.Ordinal) || SecretNames.Of(Decode(name), isParameter: true) != NameKind.Ordinary)
                pairs[i] = RedactParameter(pairs[i], depth);
            else
                pairs[i] = string.Concat(Separator().Split(pairs[i]).Select(p => p == ";" ? p : RedactParameter(p, depth)));
        }
        return string.Join('&', pairs);
    }

    private string RedactParameter(string parameter, int depth)
    {
        var equals = parameter.IndexOf('=', StringComparison.Ordinal);
        if (equals < 0)
        {
            var word = Decode(parameter);
            return word.Length >= KnownSecrets.MinLength && IsSecretSegment(word, "") ? Hide(word, UrlMark) : parameter;
        }
        var value = Decode(parameter[(equals + 1)..]);
        if (value.Length == 0)
            return parameter;
        if (IsSecretField(Decode(parameter[..equals]), value, isParameter: true))
            return $"{parameter[..equals]}={Hide(value, UrlMark)}";
        var redacted = RedactAny(value, null, depth + 1);
        return redacted == value ? parameter : $"{parameter[..equals]}={(redacted == Mark ? UrlMark : Uri.EscapeDataString(redacted))}";
    }

    private static string Decode(string parameter) => Uri.UnescapeDataString(parameter.Replace('+', ' '));

    [GeneratedRegex(@"(;)(?=[^=;]{1,100}=)")]
    private static partial Regex Separator();

    /// <summary>The same ids that <see cref="Core.Models.EndpointSignature"/> replaces with <c>{id}</c>.</summary>
    [GeneratedRegex(@"^(\d+|[0-9a-f]{8,}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$", Options | RegexOptions.IgnoreCase)]
    private static partial Regex IdSegment();

    [GeneratedRegex("[0-9A-Fa-f]", Options)]
    private static partial Regex HexDigit();
}
