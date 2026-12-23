using FluentAssertions;
using Iaet.Core.Utilities;

namespace Iaet.Core.Tests.Utilities;

public sealed class LocalPathsTests
{
    [Theory]
    [InlineData("zword not available at 'C:/Users/jane.doe/secret-folder/zword'. Put it on PATH.", "zword not available at '<local path>'. Put it on PATH.")]
    [InlineData(@"Could not find file 'C:\Users\Jane Doe\my app\a.dll'.", "Could not find file '<local path>'.")]
    [InlineData(@"cannot open C:\Users\Jane Doe\my app\a.dll: denied", "cannot open <local path>: denied")]
    [InlineData(@"no such share \\server\jane\x", "no such share <local path>")]
    [InlineData("cannot open /home/jane/a.so: denied", "cannot open <local path>: denied")]
    [InlineData("Access to /home/jane doe/x/a.so.", "Access to <local path>.")]
    public void Paths_are_replaced(string message, string expected)
    {
        LocalPaths.Hide(message).Should().Be(expected);
    }

    [Theory]
    [InlineData("Import and/or export of native/work and https://host.test/a/b")]
    [InlineData("Then re-run `iaet native analyze --project <name> --decompile`.")]
    [InlineData("zword sweep-export exited with code 3: status 5/7, 10 % done")]
    [InlineData("Search decompiled Java for System.loadLibrary(\"a\") in lib/arm64-v8a/liba.so")]
    public void Other_text_stays(string message)
    {
        LocalPaths.Hide(message).Should().Be(message);
    }
}
