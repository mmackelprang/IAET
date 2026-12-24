using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Prybar.Core.Models;
using Prybar.Native;

namespace Prybar.Specification.Tests;

/// <summary>A project on disk with copies of an invented program, and a small specification of it without any problem.</summary>
internal sealed class SpecFolder : IDisposable
{
    public const string ProgramCopy = "source/ShopFill/Program.cs";
    public const string SettingsCopy = "settings/ShopFill.exe.config";

    public const string Source = """
        namespace ShopFill;
        class Program
        {
            const int Max = 100;
            static void Load(int count)
            {
                if (count > Max)
                    throw new System.ArgumentException("Too many orders.");
                Report("Orders filled.");
            }
            static void Close()
            {
                Report("Orders filled.");
                var key = Read("[REDACTED]");
            }
        }
        class Other { void Run() {
            // At most 5 orders are filled.
            //IL_0001: Unknown result type (might be due to invalid IL)
            /*Error: could not decompile Region North*/
            int num = 0;
            string text = "";
            num++;
            if (disposing) {
            foreach (var item in items) {
            Order.Limits["Limits"] = 5; }
            return text;
            return null;
            Close();
        } } }
        """;

    public const string Settings = "<configuration>\n<add key=\"MaxRows\" value=\"500\" />\n</configuration>";

    private readonly List<EvidenceFile> _files = [];

    public SpecFolder()
    {
        Add(ProgramCopy, Source.ReplaceLineEndings("\n"), 14);
        Add(SettingsCopy, Settings);
        WriteKnowledge(SourceSamples.Sha);
        Spec = Valid with { EvidenceSha256 = WriteIndex() };
    }

    public string Project { get; } = Directory.CreateTempSubdirectory("prybar-draft-").FullName;
    public string Folder => Path.Combine(Project, "spec");
    public SpecStore Store => new(Project);

    /// <summary>The specification without a problem, with the hash of the copies.</summary>
    public AppSpec Spec { get; }

    public void Dispose() => Directory.Delete(Project, recursive: true);

    public string PathOf(string copy) => Path.Combine(Folder, "evidence", copy);

    /// <summary>Replaces a copy, with an index that fits.</summary>
    public AppSpec Replace(string file, string text)
    {
        _files.RemoveAll(f => f.File == file);
        Add(file, text.ReplaceLineEndings("\n"));
        return Spec with { EvidenceSha256 = WriteIndex() };
    }

    private void Add(string file, string text, params int[] changed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(file))!);
        File.WriteAllText(PathOf(file), text);
        _files.Add(new EvidenceFile(file, "ShopFill", "original", HashOf(Encoding.UTF8.GetBytes(text)), SourceSamples.Sha, changed));
    }

    /// <summary>Returns the hash that belongs into <c>spec.json</c>.</summary>
    private string WriteIndex()
    {
        var index = JsonSerializer.SerializeToUtf8Bytes(new { About = "Invented.", Files = _files }, NativeBinaryAnalyzer.JsonOptions);
        File.WriteAllBytes(PathOf("index.json"), index);
        return HashOf(index);
    }

    public void WriteKnowledge(string sha256)
    {
        var binary = new NativeBinaryInfo { Path = NativeKnowledge.AppBinariesFolder + "ShopFill.exe", Sha256 = sha256, Kind = AppFileKind.DotNet, Format = BinaryFormat.Pe };
        Directory.CreateDirectory(Path.Combine(Project, "knowledge"));
        File.WriteAllText(Path.Combine(Project, "knowledge", NativeKnowledge.BinariesFile), JsonSerializer.Serialize(new { Binaries = (NativeBinaryInfo[])[binary] }, NativeBinaryAnalyzer.JsonOptions));
    }

    private static string HashOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    // ── Specification ────────────────────────────────────────────────────────

    public static SpecFact Fact(string id, FactKind kind, string quote, int line, string file = ProgramCopy, EvidenceKind evidence = EvidenceKind.Derivation) => new()
    {
        Id = id, Kind = kind, Subject = "Program.Load", Value = "value of " + id, Quote = quote, File = file, Line = line, Sha256 = SourceSamples.Sha, Evidence = evidence, ByAgent = kind == FactKind.Code,
    };

    public static SpecEntry Entry(string id, EntryKind kind, Certainty certainty, params IReadOnlyList<string> basedOn) =>
        new() { Id = id, Kind = kind, Title = "Title of " + id, Text = "Text of " + id, Certainty = certainty, BasedOn = basedOn };

    public static AppSpec Valid { get; } = new()
    {
        Program = "ShopFill.exe",
        Facts =
        [
            Fact("F-1", FactKind.Message, "Report(\"Orders filled.\");", 9),
            Fact("F-2", FactKind.Code, "if (count > Max)", 7),
            Fact("F-3", FactKind.Setting, "<add key=\"MaxRows\" value=\"500\" />", 2, SettingsCopy, EvidenceKind.Observation) with { Subject = "MaxRows" },
        ],
        Entries =
        [
            Entry("FEA-1", EntryKind.Feature, Certainty.Inferred, "F-1") with { Reason = "The message names orders." },
            Entry("REQ-1", EntryKind.Requirement, Certainty.FromCode, "F-1", "F-2") with { Feature = "FEA-1" },
            Entry("REQ-2", EntryKind.Requirement, Certainty.Unknown) with { Feature = "FEA-1", NoTestReason = "Nothing is known about it." },
            Entry("DES-1", EntryKind.Design, Certainty.Observed, "F-3") with { Design = DesignKind.Configuration },
            Entry("TST-1", EntryKind.Test, Certainty.FromCode) with { Given = "101 orders", When = "it runs", Then = "it stops", ExpectedFrom = "F-2", Covers = ["REQ-1"] },
            Entry("QUE-1", EntryKind.Question, Certainty.Unknown) with { WhyItMatters = "It decides the order.", ProposedAnswer = "Yes", Affects = ["REQ-2"], Importance = 1 },
        ],
        LastIds = new Dictionary<string, int> { ["F"] = 3, ["FEA"] = 1, ["REQ"] = 3, ["DES"] = 1, ["TST"] = 1, ["QUE"] = 1 },
        Retired = ["REQ-3"],
        Notes = ["A note."],
    };

    /// <summary>Changes one entry.</summary>
    public static AppSpec With(AppSpec spec, string id, Func<SpecEntry, SpecEntry> change) => spec with { Entries = [.. spec.Entries.Select(e => e.Id == id ? change(e) : e)] };

    public static OwnerAnswers Answered(string id, params IReadOnlyList<string> facts) => new() { Answers = [new OwnerAnswer(id, "Yes.", DateTimeOffset.UnixEpoch, facts)] };

    public static OwnerAnswers Corrected(string id) => new() { Corrections = [new OwnerAnswer(id, "Only open orders.", DateTimeOffset.UnixEpoch, [])] };

    public static OwnerAnswers Decided(string id) => new() { Decisions = [new OwnerDecision(id, RebuildDecision.Keep, null, DateTimeOffset.UnixEpoch)] };
}
