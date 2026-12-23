namespace Prybar.Core.Abstractions;

public interface ISecretsStore
{
    Task SetAsync(string projectName, string key, string value, CancellationToken ct = default);
    Task<string?> GetAsync(string projectName, string key, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> ListAsync(string projectName, CancellationToken ct = default);
    /// <summary>
    /// Every stored value of every project, for hiding them in exports. Unlike <see cref="ListAsync"/> it has values that
    /// another one replaces and those in a projects folder that is not in use.
    /// </summary>
    Task<IReadOnlyList<KeyValuePair<string, string>>> ListAllAsync(CancellationToken ct = default);

    Task RemoveAsync(string projectName, string key, CancellationToken ct = default);
}
