namespace Iaet.Core.Models;

/// <summary>How the decompiler run for one file ended.</summary>
public enum EngineOutcome
{
    NotRun,
    FunctionsFound,

    /// <summary>The file holds no machine code, so there was nothing to find.</summary>
    NoCode,

    /// <summary>The engine finished and found no functions in a file with code.</summary>
    NothingFound,

    /// <summary>The engine is missing, crashed, timed out or refused the file.</summary>
    Failed,
}

/// <summary>A limitation that says why this run found no functions, and the bare reason in it.</summary>
public sealed record EngineGap(string Limitation, string? Reason);

/// <summary>What the decompiler run of the current command did. Not part of the stored knowledge.</summary>
public sealed record EngineReport(EngineOutcome Outcome, IReadOnlyList<EngineGap> Gaps);
