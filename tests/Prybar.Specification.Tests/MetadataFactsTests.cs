using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Specification.Facts;
using Prybar.Tests.Probes;

namespace Prybar.Specification.Tests;

public sealed class MetadataFactsTests
{
    private static FoundFacts Extract(string text, string file = "program.txt", string assembly = "ShopFill", params int[] changed) =>
        MetadataFacts.Extract(new EvidenceFile(file, assembly, "original", "copy", SourceSamples.Sha, changed), text.ReplaceLineEndings("\n"));

    [Fact]
    public void Each_line_of_the_program_is_a_fact()
    {
        var found = Extract("""
            target framework: .NETFramework,Version=v4.0
            runtime version: v4.0.30319
            reference: System.Data 4.0.0.0
            reference: System.Data.Linq 4.0.0.0
            native call: user32.dll!MessageBoxW
            address: https://shop.test/orders
            address: https://shop.test/?token=REDACTED_SECRET
            assembly version: 1.2.0.0
            file version: 1.2.3.4

            """, changed: 7);

        found.Facts.Select(f => (f.Kind, f.Subject, f.Value, f.Line)).Should().Equal(
            (FactKind.Metadata, "target framework", ".NETFramework,Version=v4.0", 1),
            (FactKind.Platform, "target framework", "Microsoft's support for .NET Framework 4 ended on 2016-01-12.", 1),
            (FactKind.Metadata, "runtime version", "v4.0.30319", 2),
            (FactKind.Reference, "reference", "System.Data 4.0.0.0", 3),
            (FactKind.Reference, "reference", "System.Data.Linq 4.0.0.0", 4),
            (FactKind.Platform, "System.Data.Linq", "LINQ to SQL is not part of current .NET.", 4),
            (FactKind.NativeCall, "native call", "user32.dll!MessageBoxW", 5),
            (FactKind.Address, "address", "https://shop.test/orders", 6),
            (FactKind.Metadata, "assembly version", "1.2.0.0", 8),
            (FactKind.Metadata, "file version", "1.2.3.4", 9));
        found.Facts.Should().OnlyContain(f => f.Evidence == EvidenceKind.Observation && f.File == "program.txt" && f.Sha256 == SourceSamples.Sha && f.Id.Length == 0);
        found.Facts[1].Quote.Should().Be("target framework: .NETFramework,Version=v4.0");
        found.Facts[1].Limitations.Should().Equal(PlatformNotes.SourceLimit, PlatformNotes.InPlaceLimit);
        found.Notes.Should().Equal("program.txt: 1 fact was left out, because a value in its lines is hidden.");
    }

    [Fact]
    public void What_the_program_says_about_its_build_is_read_with_its_limits()
    {
        var found = Extract("""
            PDB file: D:\work\ShopFill\obj\Release\ShopFill.pdb
            PDB file: C:\Users\(user)\ShopFill.pdb
            PDB file: /_/src/ShopFill.pdb
            PDB file: ShopFill.pdb
            processor: AnyCPU
            build: optimized
            product: Shop Tools
            company: Shop Ltd.
            copyright: Copyright © Shop 2009
            description: Fills orders: every night
            not read: the product, because it is too long
            """);

        found.Facts.Should().OnlyContain(f => f.Kind == FactKind.Metadata && f.Evidence == EvidenceKind.Observation);
        found.Facts.Select(f => (f.Subject, f.Value)).Should().Equal(
            ("PDB file", "D:\\work\\ShopFill\\obj\\Release\\ShopFill.pdb"), ("PDB file", "C:\\Users\\(user)\\ShopFill.pdb"), ("PDB file", "/_/src/ShopFill.pdb"), ("PDB file", "ShopFill.pdb"),
            ("processor", "AnyCPU"), ("build", "optimized"), ("product", "Shop Tools"), ("company", "Shop Ltd."), ("copyright", "Copyright © Shop 2009"), ("description", "Fills orders: every night"));
        found.Facts[0].Limitations.Should().Equal(MetadataFacts.PdbLimit);
        found.Facts[1].Limitations.Should().Equal(MetadataFacts.PdbLimit, MetadataFacts.UserLimit);
        found.Facts[2].Limitations.Should().Equal(MetadataFacts.PdbLimit, MetadataFacts.MappedLimit);
        found.Facts[3].Limitations.Should().Equal(MetadataFacts.PdbLimit, MetadataFacts.NameLimit);
        found.Facts[5].Limitations.Should().Equal("The path of the PDB file has a folder Release.");
        found.Facts.Skip(4).Where(f => f.Subject != "build").Should().OnlyContain(f => f.Limitations.Count == 0);
        found.Notes.Should().Equal("program.txt: not read: the product, because it is too long.");
    }

    [Theory]
    [InlineData("company: Microsoft\ncopyright: Copyright © Microsoft 2012\nproduct: ShopFill", "company copyright product")]
    [InlineData("copyright: Copyright ©  Microsoft  2012\nproduct: Shop Tools\ncompany: Microsoft", "copyright company")]
    [InlineData("product: ShopFill\ncompany: Shop Ltd.\ncopyright: Copyright © Microsoft 2012", "product")]
    [InlineData("company: Microsoft\ncopyright: Copyright © Shop 2012", "")]
    [InlineData("company: Microsoft", "")]
    [InlineData("company: Microsoft Corporation\ncopyright: © Microsoft Corporation. All rights reserved.", "")]
    [InlineData("product: shopfill\ndescription: ShopFill", "")]
    public void Texts_that_a_template_writes_need_not_name_the_maker(string text, string limited)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(limited);

        Extract(text).Facts.Where(f => f.Limitations.SequenceEqual([MetadataFacts.TemplateLimit])).Select(f => f.Subject).Should().Equal(limited.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void A_hidden_company_or_copyright_gives_no_limit() =>
        Extract("company: Microsoft\ncopyright: Copyright © Microsoft 2012", changed: 2).Facts.Should().ContainSingle().Which.Limitations.Should().BeEmpty();

    [Theory]
    [InlineData("not optimized", @"D:\work\ShopFill\obj\x86\Debug\ShopFill.pdb", true, "Debug")]
    [InlineData("not optimized", @"D:\Debug\ShopFill\obj\release\ShopFill.pdb", true, "release")] // The one that is nearest to the file.
    [InlineData("optimized", "/_/src/Release/ShopFill.pdb", false, "Release")]
    [InlineData("optimized", @"D:\work\ReleaseTools\Debug.pdb", false, null)]
    [InlineData("not optimized", "Debug", true, null)]
    [InlineData("not optimized", null, true, null)]
    public void A_build_says_no_more_about_its_configuration_than_the_path_does(string build, string? path, bool isLimited, string? folder)
    {
        var lines = new List<string> { $"build: {build}" };
        if (path is not null)
            lines.Add($"PDB file: {path}");
        foreach (var text in new[] { string.Join('\n', lines), string.Join('\n', lines.AsEnumerable().Reverse()) })
        {
            Extract(text).Facts.Single(f => f.Subject == "build").Limitations.Should().Equal(
                [.. isLimited ? [MetadataFacts.BuildLimit] : (string[])[], .. folder is null ? [] : (string[])[$"The path of the PDB file has a folder {folder}."]]);
        }
    }

    [Fact]
    public void A_hidden_path_says_nothing_about_the_build() =>
        Extract("PDB file: D:\\Debug\\ShopFill.pdb\nbuild: optimized", changed: 1).Facts.Should().ContainSingle().Which.Limitations.Should().BeEmpty();

    [Fact]
    public void The_facts_of_a_library_name_it()
    {
        var found = Extract("target framework: .NETFramework,Version=v4.0\nreference: System.Web 4.0.0.0\nsomething else\n", "libraries/Shop.Core.txt", "Shop.Core");

        found.Facts.Select(f => (f.Kind, f.Subject)).Should().Equal(
            (FactKind.Metadata, "Shop.Core: target framework"), (FactKind.Reference, "Shop.Core: reference"), (FactKind.Platform, "Shop.Core: System.Web"));
        found.Notes.Should().Equal("libraries/Shop.Core.txt: lines of an unknown form were not read (line 3).");
    }

    [Theory]
    [InlineData("System.Data.Linq", "LINQ to SQL is not part of current .NET.")]
    [InlineData("system.data.linq 3.5.0.0", "LINQ to SQL is not part of current .NET.")]
    [InlineData("System.Runtime.Remoting", ".NET Remoting is not part of current .NET.")]
    [InlineData("System.EnterpriseServices", "System.EnterpriseServices (COM+) is not part of current .NET.")]
    [InlineData("System.Workflow.Runtime", "Windows Workflow Foundation is not part of current .NET.")]
    [InlineData("System.Workflow.Activities", "Windows Workflow Foundation is not part of current .NET.")]
    [InlineData("System.Workflow.ComponentModel", "Windows Workflow Foundation is not part of current .NET.")]
    [InlineData("System.Web", "ASP.NET Web Forms is not part of current .NET. Of the namespace System.Web, current .NET itself contains the class HttpUtility, and Microsoft's package Microsoft.AspNetCore.SystemWebAdapters has HttpContext and other types.")]
    [InlineData("System.Data", null)]
    [InlineData("System.Data.Linq.Extra", null)]
    [InlineData("System.Windows.Forms", null)]
    [InlineData("PresentationFramework", null)]
    [InlineData("System.ServiceProcess", null)]
    [InlineData("System.ServiceModel", null)]
    [InlineData("System.Configuration", null)]
    [InlineData("System.Web.HttpUtility", null)]
    [InlineData("", null)]
    public void Only_what_current_dotnet_does_not_have_gets_a_note(string reference, string? note) => PlatformNotes.For(reference).Should().Be(note);

    [Theory]
    [InlineData(".NETFramework,Version=v4.0,Profile=Client", "Microsoft's support for .NET Framework 4 ended on 2016-01-12.")]
    [InlineData(".NETFramework,Version=v4.6", "Microsoft's support for .NET Framework 4.6 ended on 2022-04-26.")]
    [InlineData(".NETCoreApp,Version=v3.1", "Microsoft's support for .NET Core 3.1 ended on 2022-12-13.")]
    [InlineData(".NETCoreApp,Version=v8.0", "Microsoft's support for .NET 8 ended on 2026-11-10.")]
    [InlineData(".NETFramework,Version=v2.0", null)]
    [InlineData(".NETFramework,Version=v3.5", null)]
    [InlineData(".NETFramework,Version=v4.6.2", null)]
    [InlineData(".NETFramework,Version=v4.8", null)]
    [InlineData(".NETCoreApp,Version=v10.0", null)]
    [InlineData(".NETStandard,Version=v2.0", null)]
    public void A_version_out_of_support_has_the_date(string targetFramework, string? value) =>
        (PlatformNotes.SupportOf(targetFramework)?.Value).Should().Be(value);

    [Fact]
    public void Many_lines_are_read_in_linear_time() =>
        LinearTime.Check(size => string.Concat(Enumerable.Range(0, size).Select(n => $"native call: a.dll!Call{n}\nreference: REDACTED {n}\nunknown\n")), 20_000, text => Extract(text));
}
