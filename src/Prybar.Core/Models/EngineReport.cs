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
    /// <summary>Ghidra should have found the functions, but it failed or was not found, so they are from zword.</summary>
    public bool ZwordStoodIn { get; init; }

    /// <summary>Entry addresses of all functions the engine found, including those that are not stored.</summary>
    public IReadOnlySet<ulong> Starts { get; init; } = new HashSet<ulong>();

    /// <summary>The user said that Ghidra must not be used, by naming zword or with <c>--no-ghidra</c>.</summary>
    public bool GhidraRuledOut { get; init; }

    /// <summary>The limitation about a debug file that was found and not used; null when there is none.</summary>
    public string? DebugFileNote { get; init; }

    /// <summary>Limitations that speak only about the functions of this run. They go when those functions are not used.</summary>
    public IReadOnlyList<string> FunctionNotes { get; init; } = [];

    /// <summary>For each stored limitation without its local paths, the text with them. For the console only.</summary>
    public IReadOnlyDictionary<string, string> FullMessages { get; init; } = new Dictionary<string, string>();
}
