using Prybar.Export;

namespace Prybar.Explorer;

/// <summary>Keeps what <see cref="RedactedCatalog.CreateForFilesAsync"/> found, between the requests of a browser.</summary>
public sealed class LearnedSecrets
{
    private volatile Tuple<string, TrafficRedactor>? _last;

    internal string? State => _last?.Item1;

    internal TrafficRedactor? Redactor => _last?.Item2;

    internal void Set(string state, TrafficRedactor redactor) => _last = Tuple.Create(state, redactor);
}
