using FluentAssertions;
using Prybar.Core.Models;

namespace Prybar.Native.Tests;

/// <summary>
/// Projects hold these texts, and a later run recognizes them. With other words, results of an earlier version of Prybar
/// would no longer be understood. So a change here needs code that also knows the old text.
/// </summary>
public sealed class StoredTextsTests
{
    private const string MoreTime = "Raise --ghidra-timeout (in minutes; the analysis only gets more time with a value above 30) and run the analysis again.";

    [Theory]
    [InlineData(EngineRun.MoreTime, MoreTime)]
    [InlineData(EngineRun.AnalysisTimedOut, "Ghidra stopped its analysis at the time limit; functions, calls and names can be missing. " + MoreTime)]
    [InlineData(EngineRun.GhidraRunFailed, "Ghidra run failed: ")]
    [InlineData(EngineRun.ZwordRunFailed, "zword run failed: ")]
    [InlineData(EngineRun.NoPseudocode, "Pseudocode not exported — re-run with --decompile to include it.")]
    [InlineData(EarlierResults.Marker, "From an earlier run of Prybar on the same bytes")]
    [InlineData(EarlierResults.FormerMarker, "From an earlier run of IAET on the same bytes")]
    [InlineData(EarlierResults.OtherNames, " Names in it can differ, because only one of the two runs used the debug file.")]
    [InlineData(EarlierResults.CodeNote, "The pseudocode of ")]
    [InlineData(EarlierResults.CodeTimedOut, " Ghidra had stopped that analysis at the time limit.")]
    [InlineData(EarlierResults.CodeFromEarlier, " is from an earlier run on the same bytes; the last run did not ask for it.")]
    [InlineData(NativeBinaryAnalyzer.TablesNotRead, "import and export tables were not read")]
    [InlineData(NativeBinaryAnalyzer.NoCode, "No section or segment of this file is marked as code and it has no entry point, so there are no functions to recover. Code inside resources or data was not looked for.")]
    public void Text_is_not_reworded(string text, string stored) => text.Should().Be(stored);

    [Fact]
    public void Notes_about_the_debug_file_are_not_reworded()
    {
        var file = new RecordedDebugFile("Shop.pdb", "x", "1", null);

        (file with { Path = null }).NoteFor(false).Should().Be("The program names a debug file (Shop.pdb) that was not found; function names are made up by the engine.")
            .And.StartWith(RecordedDebugFile.NotFoundStart);
        file.NoteFor(false).Should().Be("The debug file Shop.pdb could not be loaded by Ghidra, because it belongs to another build or is damaged, and was not used.")
            .And.StartWith(RecordedDebugFile.NoteStart);
        file.Harmful().NoteFor(null).Should().Be("The debug file Shop.pdb made Ghidra fail and was not used.");
        file.Unreadable().NoteFor(null).Should().Be("The debug file Shop.pdb could not be read and was not used.");
    }

    [Fact]
    public void Stored_limitations_are_recognized()
    {
        var binary = new NativeBinaryInfo { Path = "a.exe", Sha256 = "1", Format = BinaryFormat.Pe, DebugFile = new DebugFileInfo("Shop.pdb", DebugFileState.NotUsed, "1") };

        NativeBinaryAnalyzer.OnlyGhidraCouldUseDebugFile(binary).Should().BeTrue();
        NativeBinaryAnalyzer.OnlyGhidraCouldUseDebugFile(binary with { Limitations = ["The debug file Shop.pdb made Ghidra fail and was not used."] }).Should().BeFalse();
        NativeBinaryAnalyzer.GhidraFailed(binary).Should().BeFalse();
        NativeBinaryAnalyzer.GhidraFailed(binary with { Limitations = ["Ghidra run failed: exit code 1"] }).Should().BeTrue();
    }
}
