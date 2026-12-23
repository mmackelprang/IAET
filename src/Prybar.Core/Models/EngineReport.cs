namespace Prybar.Core.Models;

/// <summary>How the decompiler run for one file ended.</summary>
public enum EngineOutcome
{
    NotRun,
    FunctionsFound,

    /// <summary>The headers mark nothing as code, so there was nothing to find.</summary>
    NoCode,

    /// <summary>The engine finished and found no functions in a file with code.</summary>
    NothingFound,

    /// <summary>The engine is missing, crashed, timed out or refused the file.</summary>
    Failed,
}

/// <summary>A limitation that says why this run found no functions, and the bare reason in it.</summary>
public sealed record EngineGap(string Limitation, string? Reason);

/// <summary>What the decompiler run of the current command did. Not part of the stored knowledge.</summary>
public sealed record EngineReport(EngineOutcome Outcome, IReadOnlyList<EngineGap> Gaps)
{
    /// <summary>For each stored limitation without its local paths, the text with them. For the console only.</summary>
    public IReadOnlyDictionary<string, string> FullMessages { get; init; } = new Dictionary<string, string>();
}
