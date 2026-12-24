using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Prybar.Core.Models;
using Prybar.Export;
using Prybar.Native;
using Prybar.Tests.Probes;

namespace Prybar.Specification.Tests;

/// <summary>A project on disk with the results of an analysis of the invented program in Samples/ShopFill, and what an analyst and the owner said about it.</summary>
internal sealed class ShopFillProject : IDisposable
{
    private const string Source = "native/source/ShopFill.exe/0123456789abcdef-9.1.0";

    public static string Samples { get; } = Path.Combine(AppContext.BaseDirectory, "Samples", "ShopFill");

    public string Folder { get; } = Directory.CreateTempSubdirectory("prybar-shopfill-").FullName;
    public SpecStore Store => new(Folder);

    public void Dispose() => Directory.Delete(Folder, recursive: true);

    /// <summary>Runs the same steps as the commands: the analysis (its results are written here), the facts, the draft and the words of the owner.</summary>
    /// <param name="draft">Another draft than the one of the sample. It gets no words of the owner.</param>
    public async Task<IReadOnlyList<string>> CreateAsync(string? draft = null)
    {
        var draftFile = Path.Combine(Samples, "draft.json");
        if (draft is not null)
            await File.WriteAllTextAsync(draftFile = Path.Combine(Folder, "draft.json"), draft);
        foreach (var file in Directory.GetFiles(Samples, "*.cs"))
            Put($"{Source}/{Path.GetFileName(file)}", Lines(file));
        var settings = Lines(Path.Combine(Samples, "ShopFill.exe.config"));
        var settingsCopy = $"native/settings/{HashOf(settings)[..16]}-ShopFill.exe.config";
        Put(settingsCopy, settings);
        var image = TestAssembly.CreateProgram("ShopFill", "ShopFill", "Program", new TestAssembly.Build
        {
            Pdb = @"C:\Users\jane.doe\source\ShopTools\ShopFill\obj\Release\ShopFill.pdb", DebuggingModes = 2,
            Texts = [("AssemblyProductAttribute", "Shop Tools"), ("AssemblyCompanyAttribute", ""), ("AssemblyDescriptionAttribute", "Fills the orders of the shop.")],
        });
        Put(NativeKnowledge.AppBinariesFolder + "ShopFill.exe", image);

        var binary = new NativeBinaryInfo
        {
            Path = NativeKnowledge.AppBinariesFolder + "ShopFill.exe", Sha256 = HashOf(image), Kind = AppFileKind.DotNet, Format = BinaryFormat.Pe, SourceFolder = Source, SourceFileCount = 7, TypeTotal = 7,
            Assemblies = [new DotNetAssembly { Name = "ShopFill", Version = "1.0.0.0", TargetFramework = ".NETFramework,Version=v4.0", References = [new("System.Core", "4.0.0.0", true), new("System.Data", "4.0.0.0", true), new("System.Data.Linq", "4.0.0.0", true)], ReferenceTotal = 3 }],
        };
        var inventory = new AppInventory
        {
            Folder = "C:/shop", Program = "ShopFill.exe", SettingsCopy = settingsCopy, SettingsSha256 = HashOf(settings), OtherFiles = 12, TotalFiles = 2,
            KindCounts = new Dictionary<AppFileKind, int> { [AppFileKind.DotNet] = 1, [AppFileKind.Unreadable] = 1 },
            NotAnalyzed = new Dictionary<string, int> { ["access was denied"] = 1 },
            Files =
            [
                new AppFile { Path = "ShopFill.exe", Kind = AppFileKind.DotNet, Role = "command line program", IsMain = true, AnalyzedAs = binary.Path },
                new AppFile { Path = "Shop.Extra.dll", Kind = AppFileKind.Unreadable, NotAnalyzedReason = "access was denied" },
            ],
        };
        Put("knowledge/" + NativeKnowledge.BinariesFile, JsonSerializer.SerializeToUtf8Bytes(new { Binaries = (NativeBinaryInfo[])[binary] }, NativeBinaryAnalyzer.JsonOptions));
        Put("knowledge/" + NativeKnowledge.InventoryFile, JsonSerializer.SerializeToUtf8Bytes(inventory, NativeBinaryAnalyzer.JsonOptions));

        var redactor = new TrafficRedactor([]);
        await FactsRun.WriteAsync(Folder, redactor, TimeSpan.Zero);
        var applied = await DraftRun.ApplyAsync(Folder, draftFile, redactor, TimeSpan.Zero);
        if (applied.Problems.Count == 0 && draft is null)
            File.Copy(Path.Combine(Samples, "answers.json"), Path.Combine(Store.Folder, "answers.json"));
        return applied.Problems;
    }

    /// <summary>Analyzes a new build whose <c>Program.cs</c> has other code, and reads its facts.</summary>
    /// <param name="edit">Changes the source.</param>
    /// <param name="isSameFile">Only the source is written differently, as by another decompiler.</param>
    public async Task<FactsResult> BuildAgainAsync(Func<string, string> edit, bool isSameFile = false)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var source = Path.Combine(Folder, Source, "Program.cs");
        await File.WriteAllTextAsync(source, edit(await File.ReadAllTextAsync(source)));
        if (!isSameFile)
        {
            var program = Path.Combine(Folder, NativeKnowledge.AppBinariesFolder + "ShopFill.exe");
            var before = await File.ReadAllBytesAsync(program);
            byte[] image = [.. before, 0];
            await File.WriteAllBytesAsync(program, image);
            var results = Path.Combine(Folder, "knowledge", NativeKnowledge.BinariesFile);
            await File.WriteAllTextAsync(results, (await File.ReadAllTextAsync(results)).Replace(HashOf(before), HashOf(image), StringComparison.Ordinal));
        }
        return await FactsRun.WriteAsync(Folder, new TrafficRedactor([]), TimeSpan.Zero);
    }

    private static byte[] Lines(string file) => Encoding.UTF8.GetBytes(File.ReadAllText(file).ReplaceLineEndings("\n"));

    private void Put(string path, byte[] bytes)
    {
        var full = Path.Combine(Folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
    }

    private static string HashOf(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
