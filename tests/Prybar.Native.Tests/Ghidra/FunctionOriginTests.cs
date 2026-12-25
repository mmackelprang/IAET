using System.Text.RegularExpressions;
using FluentAssertions;
using Prybar.Core.Models;
using Prybar.Native.Ghidra;

namespace Prybar.Native.Tests.Ghidra;

public sealed partial class FunctionOriginTests
{
    [Theory]
    [InlineData("/d:/build/vc/include/vector", false, "Fill", CodeOrigin.Library)]
    [InlineData("/c:/tools/vc/tools/msvc/14.0/src/start.cpp", false, "Fill", CodeOrigin.Library)]
    [InlineData("/f:/sources/crt_bld/self_x86/start.c", false, "Fill", CodeOrigin.Library)]
    [InlineData("/f:/sources/vc/crt/src/start.c", false, "Fill", CodeOrigin.Library)]
    [InlineData("/c:/tools/vc98/crt/src/start.c", false, "Fill", CodeOrigin.Library)]
    [InlineData("/d:/build/vctools/crt/start.cpp", false, "Fill", CodeOrigin.Library)]
    [InlineData("/d:/build/vctools/crt_start/start.cpp", false, "Fill", CodeOrigin.Library)]
    [InlineData("/d:/build/crts/ucrt/stdio/print.cpp", false, "Fill", CodeOrigin.Library)]
    [InlineData("/c:/tools/windows kits/10/shared.h", false, "Fill", CodeOrigin.Library)]
    [InlineData("/c:/tools/microsoft sdks/windows/shared.h", false, "Fill", CodeOrigin.Library)]
    [InlineData("/d:/build/public/sdk/inc/shared.h", false, "Fill", CodeOrigin.Library)]
    [InlineData("/c:/tools/vc/atlmfc/include/window.h", false, "Fill", CodeOrigin.Library)]
    [InlineData("/c:/tools/vc98/atl/include/window.h", false, "Fill", CodeOrigin.Library)]
    [InlineData("/c:/tools/vc98/mfc/src/window.cpp", false, "Fill", CodeOrigin.Library)]
    [InlineData("/c:/tools/vc98/include/vector", false, "Fill", CodeOrigin.Library)]
    [InlineData(@"C:\Tools\Windows Kits\10\shared.h", false, "Fill", CodeOrigin.Library)]
    [InlineData("/c:/work/shopfill/orders.cpp", false, "Fill", CodeOrigin.Own)]
    [InlineData("/c:/work/shop/crt/src/orders.cpp", false, "Fill", CodeOrigin.Own)]
    [InlineData("/c:/work/ucrt/orders.cpp", false, "Fill", CodeOrigin.Own)]
    [InlineData("/c:/work/vctools/orders.cpp", false, "Fill", CodeOrigin.Own)]
    [InlineData("/c:/work/atlmfc/orders.cpp", false, "Fill", CodeOrigin.Own)]
    [InlineData("/c:/work/public/sdk/orders.cpp", false, "Fill", CodeOrigin.Own)]
    [InlineData("/c:/work/shopfill/orders.cpp", true, "std::fill", CodeOrigin.Own)]
    [InlineData(null, true, "Fill", CodeOrigin.Library)]
    [InlineData("", true, "Fill", CodeOrigin.Library)]
    [InlineData(null, false, "std::fill", CodeOrigin.Library)]
    [InlineData(null, false, "_RTC_Check", CodeOrigin.Library)]
    [InlineData(null, false, "Shop::std::fill", CodeOrigin.Unknown)]
    [InlineData(null, false, "FUN_00401000", CodeOrigin.Unknown)]
    [InlineData("", false, "Fill", CodeOrigin.Unknown)]
    public void Origin_follows_the_source_path_then_the_marks_of_a_library(string? path, bool known, string name, CodeOrigin expected) =>
        FunctionOrigin.Of(path, known, name).Should().Be(expected);

    /// <summary>The script puts library code behind the program's own code, so that the limit cuts it first.</summary>
    [Fact]
    public async Task Script_knows_the_same_library_marks()
    {
        var script = await ReadScriptAsync();

        Marks(script, "LIBRARY_FOLDERS").Should().Equal(FunctionOrigin.LibraryFolders);
        Marks(script, "LIBRARY_NAMES").Should().Equal(FunctionOrigin.LibraryNames);
    }

    [Fact]
    public async Task Script_and_runner_have_the_same_version()
    {
        GhidraHeadlessRunner.ScriptVersion.Should().Be("3");
        Version().Match(await ReadScriptAsync()).Groups["version"].Value.Should().Be(GhidraHeadlessRunner.ScriptVersion);
    }

    private static async Task<string> ReadScriptAsync()
    {
        var folder = Directory.CreateTempSubdirectory("prybar-script-").FullName;
        try
        {
            return await File.ReadAllTextAsync(await GhidraHeadlessRunner.MaterializeScriptAsync(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static IEnumerable<string> Marks(string script, string constant)
    {
        var start = script.IndexOf($"String[] {constant} = {{", StringComparison.Ordinal);
        start.Should().BePositive();
        return Quoted().Matches(script[start..script.IndexOf("};", start, StringComparison.Ordinal)]).Select(m => m.Groups["text"].Value);
    }

    [GeneratedRegex("\"(?<text>[^\"]*)\"", RegexOptions.ExplicitCapture)]
    private static partial Regex Quoted();

    [GeneratedRegex("SCRIPT_VERSION = \"(?<version>[^\"]*)\"", RegexOptions.ExplicitCapture)]
    private static partial Regex Version();
}
