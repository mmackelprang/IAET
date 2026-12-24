using System.Text.Json.Serialization;
using Prybar.Core.Models;

namespace Prybar.Specification;

public enum FactKind { Table, Procedure, SqlText, Argument, Message, Failure, Step, Setting, Metadata, Reference, NativeCall, Address, Platform, Code }

public enum EntryKind { Feature, Requirement, Design, Test, Question }

/// <summary>How a statement is known. Code shows what a program is made to do, not that it works.</summary>
public enum Certainty
{
    /// <summary>Seen in a recording of the running application, or stated literally in a file.</summary>
    Observed,

    /// <summary>Read from code, also decompiled code. Not seen running.</summary>
    FromCode,

    /// <summary>Concluded from facts; <see cref="SpecEntry.Reason"/> says how.</summary>
    Inferred,

    /// <summary>The owner said so.</summary>
    Confirmed,

    /// <summary>Not established, so it becomes a question.</summary>
    Unknown,
}

/// <summary>What the owner wants of a requirement in a rebuild.</summary>
public enum RebuildDecision { Undecided, Keep, Change, Drop }

public enum DesignKind { Component, Data, Interface, ExternalSystem, Configuration, Runtime }

/// <summary>What a question is about when no file of a program can say it, so that a document can show it in its place.</summary>
public enum QuestionTopic { Users }

/// <summary>One thing found in a file of the application.</summary>
public sealed record SpecFact
{
    /// <summary>Empty until the fact is part of a specification; every stored fact has one.</summary>
    [JsonRequired]
    public string Id { get; init; } = string.Empty;
    public required FactKind Kind { get; init; }

    /// <summary>The type and member, or the name of a setting, table or file. With kind and value it identifies the fact.</summary>
    public required string Subject { get; init; }
    public required string Value { get; init; }
    public required string Quote { get; init; }
    public required string File { get; init; }

    /// <summary>Counted from 1; 0 when the fact has no line.</summary>
    public int Line { get; init; }

    /// <summary>Of the original file, not of its copy with hidden credentials.</summary>
    public required string Sha256 { get; init; }
    public required EvidenceKind Evidence { get; init; }

    /// <summary>Added by an agent, not found by Prybar.</summary>
    public bool ByAgent { get; init; }
    public IReadOnlyList<string> Limitations { get; init; } = [];

    /// <summary>Of a text that is written to the console, whether the call ends the line after it. It is only known until equal facts are joined, and not stored.</summary>
    internal bool? EndsLine { get; init; }
}

/// <summary>A feature, requirement, design entry, test or question. Which of the optional values it has depends on its kind.</summary>
public sealed record SpecEntry
{
    public required string Id { get; init; }
    public required EntryKind Kind { get; init; }
    public required string Title { get; init; }
    public required string Text { get; init; }
    public required Certainty Certainty { get; init; }

    /// <summary>Ids of the facts and answered questions that this entry rests on.</summary>
    public IReadOnlyList<string> BasedOn { get; init; } = [];
    public string? Reason { get; init; }

    /// <summary>Id of the feature that a requirement belongs to.</summary>
    public string? Feature { get; init; }
    public DesignKind? Design { get; init; }
    public bool LooksLikeDefect { get; init; }
    public string? NoTestReason { get; init; }

    public string? Given { get; init; }
    public string? When { get; init; }
    public string? Then { get; init; }

    /// <summary>Ids of the requirements that a test covers.</summary>
    public IReadOnlyList<string> Covers { get; init; } = [];

    /// <summary>Where the expected result of a test comes from.</summary>
    public string? ExpectedFrom { get; init; }

    public string? WhyItMatters { get; init; }
    public string? ProposedAnswer { get; init; }

    /// <summary>Ids of the entries that the answer to a question can change.</summary>
    public IReadOnlyList<string> Affects { get; init; } = [];

    /// <summary>Of a question that asks for more than the entries in <see cref="Affects"/>, such as who uses the program.</summary>
    public QuestionTopic? Topic { get; init; }

    /// <summary>Of a question, from 1 (most important) to 3.</summary>
    public int Importance { get; init; } = 3;
}

/// <summary>Why a fact is gone although its program is the same.</summary>
public enum GoneReason
{
    /// <summary>Prybar, or the program that writes the C# source, reads the same file in another way now.</summary>
    ReadDifferently,

    /// <summary>An agent added the fact and left it out later.</summary>
    LeftOut,
}

/// <summary>An entry that may no longer be true, because code behind it changed.</summary>
/// <param name="Id">The entry.</param>
/// <param name="Members">The types and members that changed; empty when the earlier code could not be compared.</param>
/// <param name="Since">When this was found. What the owner says later does not end it.</param>
/// <param name="IsSentAgain">A draft had the entry since then. It stays here only because the owner spoke about it before.</param>
public sealed record EntryReview(
    [property: JsonRequired] string Id,
    [property: JsonRequired] IReadOnlyList<string> Members,
    [property: JsonRequired] DateTimeOffset Since,
    bool IsSentAgain = false)
{
    /// <summary>Members that did not change in the last build, but in an earlier one, and when that was found; null when there are none.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset>? Earlier { get; init; }

    /// <summary>With only the members that changed after this time.</summary>
    internal EntryReview After(DateTimeOffset at) => Earlier is null ? this : this with { Members = [.. Members.Where(m => !Earlier.TryGetValue(m, out var changed) || changed > at)] };
}

/// <summary>What the last new build changed in the code, so that a later run can show it again.</summary>
public sealed record BuildChanges(
    [property: JsonRequired] DateTimeOffset At,
    [property: JsonRequired] IReadOnlyList<string> Changed,
    [property: JsonRequired] IReadOnlyList<string> Added,
    [property: JsonRequired] IReadOnlyList<string> Removed)
{
    /// <inheritdoc cref="CodeChanges.IsNotCompared"/>
    public bool IsNotCompared { get; init; }

    /// <summary>Entries on code that did not change and calls methods that did. They can still be true, so this is only a hint.</summary>
    public IReadOnlyList<CallsChanged> Perhaps { get; init; } = [];
}

/// <param name="Id">The entry.</param>
/// <param name="Members">The changed methods that the code behind it calls.</param>
public sealed record CallsChanged([property: JsonRequired] string Id, [property: JsonRequired] IReadOnlyList<string> Members);

/// <summary>The content of <c>spec/spec.json</c>. It is output; what the owner says is in <see cref="OwnerAnswers"/>.</summary>
public sealed record AppSpec
{
    /// <summary>The format that this version of Prybar writes, and the highest one it reads.</summary>
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    public required string Program { get; init; }
    public IReadOnlyList<SpecFact> Facts { get; init; } = [];
    public IReadOnlyList<SpecEntry> Entries { get; init; } = [];

    /// <summary>The highest number given out for each prefix, so that no id is used twice.</summary>
    public IReadOnlyDictionary<string, int> LastIds { get; init; } = new Dictionary<string, int>();

    /// <summary>Ids of facts and entries that are gone.</summary>
    public IReadOnlyList<string> Retired { get; init; } = [];

    /// <summary>Facts that are gone although the file that they were read from is the same, so that nobody is told that the program changed.</summary>
    public IReadOnlyDictionary<string, GoneReason> GoneWithoutChange { get; init; } = new Dictionary<string, GoneReason>();

    /// <summary>Entries with facts in code that a new build changed. Each stays here until somebody looked at it again.</summary>
    public IReadOnlyList<EntryReview> Review { get; init; } = [];

    /// <summary>What the last new build changed in the code; null when nothing did.</summary>
    public BuildChanges? LastBuild { get; init; }

    /// <summary>
    /// Questions that the owner answered and that a draft retired later, because what is behind them changed. Their ids are in
    /// <see cref="Retired"/>. An answer means nothing without its question, so both can still be read.
    /// </summary>
    public IReadOnlyList<SpecEntry> EarlierQuestions { get; init; } = [];

    /// <summary>Of <c>spec/evidence/index.json</c> with the copies from which the facts were read. It tells which copies belong to this file after a crash.</summary>
    public string? EvidenceSha256 { get; init; }

    /// <summary>What was left out of the facts and why; replaced by each <c>spec facts</c>.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <param name="Facts">What was found, still without ids.</param>
/// <param name="Notes">What was left out and why.</param>
public sealed record FoundFacts(IReadOnlyList<SpecFact> Facts, IReadOnlyList<string> Notes);

/// <param name="Id">The question that is answered, or the entry that is corrected.</param>
/// <param name="Text">The words of the owner.</param>
/// <param name="At">When it was said.</param>
/// <param name="Facts">Ids of the facts behind it at that time.</param>
public sealed record OwnerAnswer(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Text,
    [property: JsonRequired] DateTimeOffset At,
    [property: JsonRequired] IReadOnlyList<string> Facts);

public sealed record OwnerDecision(
    [property: JsonRequired] string Id,
    [property: JsonRequired] RebuildDecision Decision,
    string? Why,
    [property: JsonRequired] DateTimeOffset At)
{
    /// <summary>Ids of the facts behind the requirement at that time.</summary>
    public IReadOnlyList<string> Facts { get; init; } = [];

    /// <summary>The title that the requirement had at that time; null when that is not known.</summary>
    public string? Title { get; init; }

    /// <summary>The text that the owner decided about; null when that is not known. Then a draft cannot change it.</summary>
    public string? Text { get; init; }
}

/// <summary>The content of <c>spec/answers.json</c>: everything that comes from the owner.</summary>
public sealed record OwnerAnswers
{
    /// <summary>The format that this version of Prybar writes, and the highest one it reads. A file without one has the first.</summary>
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    public IReadOnlyList<OwnerAnswer> Answers { get; init; } = [];
    public IReadOnlyList<OwnerDecision> Decisions { get; init; } = [];
    public IReadOnlyList<OwnerAnswer> Corrections { get; init; } = [];
}
