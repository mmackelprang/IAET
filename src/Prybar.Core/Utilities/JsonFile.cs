using System.Text.Json;

namespace Prybar.Core.Utilities;

/// <summary>Reads JSON files that people and agents edit by hand, so an error has to say which file is wrong.</summary>
public static class JsonFile
{
    /// <exception cref="InvalidDataException">The content is not JSON, or does not fit <typeparamref name="T"/>.</exception>
    public static async Task<T?> ReadAsync<T>(string path, JsonSerializerOptions? options = null, CancellationToken ct = default)
    {
        var stream = File.OpenRead(path);
        await using (stream.ConfigureAwait(false))
        {
            try
            {
                return await JsonSerializer.DeserializeAsync<T>(stream, options, ct).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                throw Invalid(path, ex);
            }
        }
    }

    /// <summary>The error to throw for a file that could not be parsed.</summary>
    public static InvalidDataException Invalid(string path, JsonException reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        return new InvalidDataException($"{path} could not be read as JSON: {reason.Message}", reason);
    }
}
