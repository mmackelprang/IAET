using Prybar.Core.Models;

namespace Prybar.Android.Extractors;

public sealed record AuthEntry
{
    public required string Key { get; init; }
    public required string Value { get; init; }
    public required string SourceFile { get; init; }
    public int? LineNumber { get; init; }
    public required string PatternType { get; init; }

    /// <summary>How sure it is that this is a credential. Low means that only a look at the source can tell.</summary>
    public ConfidenceLevel Confidence { get; init; } = ConfidenceLevel.High;
}

/// <param name="Entries">Credentials and auth headers, likely and possible ones.</param>
/// <param name="LookupKeys">How many constants were left out because they only name something, such as a preference.</param>
public sealed record AuthExtractionResult(IReadOnlyList<AuthEntry> Entries, int LookupKeys);
