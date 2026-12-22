using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Iaet.Core.Models;

namespace Iaet.Export.Generators;

/// <summary>
/// Generates an OpenAPI 3.1 YAML document from an <see cref="ExportContext"/>.
/// </summary>
public static class OpenApiGenerator
{
    /// <summary>Generates the OpenAPI 3.1 YAML string.</summary>
    public static string Generate(ExportContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var sb = new StringBuilder();

        sb.AppendLine("openapi: '3.1.0'");
        sb.AppendLine("info:");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  title: {Quote(ctx.Session.TargetApplication + " API")}");
        sb.AppendLine("  version: '1.0.0'");

        AppendServers(sb, ctx);
        var schemaNames = BuildSchemaNames(ctx);
        AppendPaths(sb, ctx, schemaNames);
        AppendComponents(sb, ctx, schemaNames);

        return sb.ToString();
    }

    // ------------------------------------------------------------------

    private static void AppendServers(StringBuilder sb, ExportContext ctx)
    {
        sb.AppendLine("servers:");

        var baseUrl = ExtractBaseUrl(ctx);
        sb.AppendLine(CultureInfo.InvariantCulture, $"  - url: '{baseUrl}'");
    }

    private static string ExtractBaseUrl(ExportContext ctx)
    {
        if (ctx.Requests.Count == 0)
            return "https://localhost";

        var uri = new Uri(ctx.Requests[0].Url);
        return string.Create(CultureInfo.InvariantCulture, $"{uri.Scheme}://{uri.Host}{(uri.IsDefaultPort ? string.Empty : $":{uri.Port}")}");
    }

    private static void AppendPaths(StringBuilder sb, ExportContext ctx, Dictionary<string, string> schemaNames)
    {
        sb.AppendLine(ctx.EndpointGroups.Count == 0 ? "paths: {}" : "paths:");

        var requests = EndpointShape.GroupBySignature(ctx.Requests);

        foreach (var pathGroup in ctx.EndpointGroups.GroupBy(g => g.Signature.NormalizedPath))
        {
            var operations = pathGroup
                .Select(g => (g.Signature, Shape: EndpointShape.From(g.Signature, requests[g.Signature.Normalized])))
                .ToList();

            // YAML limits a plain "key:" to 1024 characters, but not a key marked with "?"
            var path = Quote(operations[0].Shape.Path);
            if (path.Length <= 1000)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  {path}:");
            }
            else
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  ? {path}");
                sb.AppendLine("  :");
            }

            foreach (var (signature, shape) in operations)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    {HttpMethodToYamlKey(signature.Method)}:");
                sb.AppendLine("      summary: ''");
                AppendParameters(sb, shape);
                AppendRequestBody(sb, shape.RequestBody, ctx.RequestSchemasByEndpoint.GetValueOrDefault(signature.Normalized));
                AppendResponses(sb, shape.Responses, schemaNames.GetValueOrDefault(signature.Normalized));
            }
        }
    }

    private static void AppendParameters(StringBuilder sb, EndpointShape shape)
    {
        if (shape.PathParameters.Count + shape.QueryParameters.Count == 0)
            return;

        sb.AppendLine("      parameters:");
        foreach (var name in shape.PathParameters)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"        - name: {Quote(name)}");
            sb.AppendLine("          in: path");
            sb.AppendLine("          required: true");
            sb.AppendLine("          schema:");
            sb.AppendLine("            type: string");
        }

        foreach (var name in shape.QueryParameters)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"        - name: {Quote(name)}");
            sb.AppendLine("          in: query");
            sb.AppendLine("          schema:");
            sb.AppendLine("            type: string");
        }
    }

    private static void AppendRequestBody(StringBuilder sb, BodyShape? body, SchemaResult? schema)
    {
        if (body is null)
            return;

        sb.AppendLine("      requestBody:");
        if (body.AlwaysSent)
            sb.AppendLine("        required: true");
        sb.AppendLine("        content:");
        sb.AppendLine(CultureInfo.InvariantCulture, $"          {Quote(body.MediaType)}:");
        sb.AppendLine("            schema:");

        if (!string.IsNullOrWhiteSpace(schema?.OpenApiFragment))
        {
            AppendIndented(sb, schema.OpenApiFragment, "              ");
        }
        else if (body.FormFields.Count > 0)
        {
            sb.AppendLine("              type: object");
            sb.AppendLine("              properties:");
            foreach (var field in body.FormFields)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"                {Quote(field)}:");
                sb.AppendLine("                  type: string");
            }
        }
        else
        {
            sb.AppendLine("              type: string");
        }
    }

    private static void AppendResponses(StringBuilder sb, IReadOnlyList<ResponseShape> responses, string? schemaName)
    {
        sb.AppendLine("      responses:");
        if (responses.Count == 0)
        {
            sb.AppendLine("        default:");
            sb.AppendLine("          description: No response was captured");
        }

        foreach (var response in responses)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"        '{response.Status}':");
            sb.AppendLine(CultureInfo.InvariantCulture, $"          description: {DescribeStatus(response.Status)}");
            if (response.Media.Count == 0)
                continue;

            sb.AppendLine("          content:");
            foreach (var media in response.Media)
            {
                if (media.IsJson && !(response.HasInferredSchema && schemaName is not null))
                {
                    // JSON whose shape was not inferred: claim nothing about it
                    sb.AppendLine(CultureInfo.InvariantCulture, $"            {Quote(media.MediaType)}: {{}}");
                    continue;
                }

                sb.AppendLine(CultureInfo.InvariantCulture, $"            {Quote(media.MediaType)}:");
                sb.AppendLine("              schema:");
                sb.AppendLine(media.IsJson
                    ? $"                $ref: '#/components/schemas/{schemaName}'"
                    : "                type: string");
            }
        }
    }

    private static string DescribeStatus(int status) =>
        Enum.IsDefined((HttpStatusCode)status) ? ((HttpStatusCode)status).ToString() : $"Status {status}";

    /// <summary>Assigns each endpoint that has a usable schema a unique component name.</summary>
    private static Dictionary<string, string> BuildSchemaNames(ExportContext ctx)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, schema) in ctx.SchemasByEndpoint)
        {
            if (!string.IsNullOrWhiteSpace(schema.OpenApiFragment))
                names[key] = CSharpNames.Reserve(used, BuildSchemaRefName(key));
        }

        return names;
    }

    private static void AppendComponents(StringBuilder sb, ExportContext ctx, Dictionary<string, string> schemaNames)
    {
        if (schemaNames.Count == 0)
            return;

        sb.AppendLine("components:");
        sb.AppendLine("  schemas:");

        foreach (var (key, name) in schemaNames)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"    {name}:");
            AppendIndented(sb, ctx.SchemasByEndpoint[key].OpenApiFragment, "      ");
        }
    }

    private static void AppendIndented(StringBuilder sb, string fragment, string indent)
    {
        foreach (var line in fragment.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length > 0)
                sb.AppendLine(CultureInfo.InvariantCulture, $"{indent}{trimmed}");
        }
    }

    private static string Quote(string value) =>
        value.Any(char.IsControl)
            ? JsonSerializer.Serialize(value)
            : $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    /// <summary>
    /// Returns the lowercase YAML key for a given HTTP method (e.g. "GET" → "get").
    /// Uses a static map to avoid CA1308.
    /// </summary>
    private static string HttpMethodToYamlKey(string method) => method switch
    {
        "GET"     => "get",
        "POST"    => "post",
        "PUT"     => "put",
        "PATCH"   => "patch",
        "DELETE"  => "delete",
        "HEAD"    => "head",
        "OPTIONS" => "options",
        "TRACE"   => "trace",
        _         => method,
    };

    /// <summary>
    /// Converts a normalized key like <c>GET /api/users/{id}</c> to a safe YAML schema
    /// reference name like <c>GetApiUsersId</c>.
    /// </summary>
    private static string BuildSchemaRefName(string normalized) =>
        string.Concat(normalized.Split([' ', '/'], StringSplitOptions.RemoveEmptyEntries).Select(CSharpNames.ToPascalCase));
}
