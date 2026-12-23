using System.Text.Json;
using Prybar.Core.Models;
using Prybar.Core.Utilities;

namespace Prybar.Native.Electron;

/// <summary>Reads what a <c>package.json</c> states about its application. All of it is untrusted text.</summary>
internal static class PackageReader
{
    internal const int MaxFile = 1024 * 1024;
    internal const int MaxDependencies = 300;
    private const int MaxText = 500;

    /// <summary>Null when it is not a JSON object.</summary>
    public static PackageManifest? Read(ReadOnlyMemory<byte> json)
    {
        try
        {
            if (json.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
                json = json[3..];
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var dependencies = root.TryGetProperty("dependencies", out var list) && list.ValueKind == JsonValueKind.Object ? list.EnumerateObject().ToList() : [];
            return new PackageManifest
            {
                Name = Text(root, "productName") ?? Text(root, "name"),
                Version = Text(root, "version"),
                Description = Text(root, "description"),
                Main = Text(root, "main"),
                Dependencies = dependencies.Take(MaxDependencies).Select(d => new PackageDependency(ShortText.Of(NameOf(d), MaxText), Text(d.Value) ?? string.Empty)).ToList(),
                DependencyTotal = dependencies.Count,
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) => root.TryGetProperty(name, out var value) ? Text(value) : null;

    /// <summary>Null also for a text with half of a surrogate pair, which .NET refuses.</summary>
    private static string? Text(JsonElement value)
    {
        try
        {
            return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? ShortText.Of(text, MaxText) : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string NameOf(JsonProperty property)
    {
        try
        {
            return property.Name;
        }
        catch (InvalidOperationException)
        {
            return "(not readable)";
        }
    }
}
