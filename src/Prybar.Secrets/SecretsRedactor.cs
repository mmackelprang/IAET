using Prybar.Core.Abstractions;
using Prybar.Core.Utilities;

namespace Prybar.Secrets;

/// <summary>
/// Replaces secret values found in a string with &lt;REDACTED:KEY&gt; markers, in the forms that
/// <see cref="KnownSecrets"/> knows. Skips values shorter than 4 characters to avoid false positives.
/// </summary>
public sealed class SecretsRedactor : ISecretsRedactor
{
    private readonly ISecretsStore _store;

    public SecretsRedactor(ISecretsStore store)
    {
        _store = store;
    }

    public string Redact(string input, string projectName)
        => RedactAsync(input, projectName).GetAwaiter().GetResult();

    public async Task<string> RedactAsync(string input, string projectName, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var secrets = await _store.ListAsync(projectName, ct).ConfigureAwait(false);
        return new KnownSecrets(secrets).Replace(input, key => $"<REDACTED:{key}>");
    }
}
