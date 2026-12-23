using System.Text.Json;
using System.Text.Json.Serialization;
using Prybar.Core.Abstractions;
using Prybar.Core.Models;
using Prybar.Core.Utilities;

namespace Prybar.Cookies;

public sealed class FileCookieStore(string rootDirectory) : ICookieStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public async Task SaveSnapshotAsync(CookieSnapshotInfo snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var dir = GetSnapshotDir(snapshot.ProjectName);
        Directory.CreateDirectory(dir);

        var path = Path.Combine(dir, $"{snapshot.Id:N}.json");
        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        await AtomicFile.WriteAllTextAsync(path, json, ct).ConfigureAwait(false);
    }

    public async Task<CookieSnapshotInfo?> GetSnapshotAsync(string projectName, Guid snapshotId, CancellationToken ct = default)
    {
        var path = Path.Combine(GetSnapshotDir(projectName), $"{snapshotId:N}.json");
        if (!File.Exists(path))
            return null;

        return await JsonFile.ReadAsync<CookieSnapshotInfo>(path, JsonOptions, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CookieSnapshotInfo>> ListSnapshotsAsync(string projectName, CancellationToken ct = default)
    {
        var dir = GetSnapshotDir(projectName);
        if (!Directory.Exists(dir))
            return [];

        var results = new List<CookieSnapshotInfo>();
        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            var snapshot = await JsonFile.ReadAsync<CookieSnapshotInfo>(file, JsonOptions, ct).ConfigureAwait(false);
            if (snapshot is not null)
                results.Add(snapshot);
        }
        return results;
    }

    private string GetSnapshotDir(string projectName) =>
        Path.Combine(rootDirectory, projectName, "cookies");
}
