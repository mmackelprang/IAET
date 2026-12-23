using FluentAssertions;
using Prybar.Core.Utilities;

namespace Prybar.Core.Tests.Utilities;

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
    [InlineData(@"C:\Users\Jane Doe\my secret tool.exe: denied", "<local path>: denied")]
    [InlineData(@"cannot start C:/Users/Jane Doe/my secret tool.exe", "cannot start <local path>")]
    [InlineData(@"{""path"":""C:\\Users\\Jane Doe\\my secret tool.exe""}", @"{""path"":""<local path>""}")]
    [InlineData(@"cannot open d:\jane o'brien", "cannot open <local path>")]
    [InlineData(@"'D:\Jane O'Brien\secret\x.dll' is missing", "'<local path>' is missing")]
    [InlineData("the file is missing", "the file is missing")]
    public void Known_paths_are_replaced_whatever_they_hold(string message, string expected)
    {
        LocalPaths.Hide(message, @"C:\Users\Jane Doe\my secret tool.exe", @"D:\Jane O'Brien\", null, @"D:\", "/", "file").Should().Be(expected);
    }

    [Fact]
    public void Home_folder_is_always_known()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        LocalPaths.Hide($"cannot open {home}").Should().Be("cannot open <local path>");
        LocalPaths.Hide($"cannot open '{Path.Combine(home, "a b", "c.so")}'").Should().Be("cannot open '<local path>'");
    }

    [Theory]
    [InlineData("Import and/or export of native/work and https://host.test/a/b")]
    [InlineData("Then re-run `prybar native analyze --project <name> --decompile`.")]
    [InlineData("zword sweep-export exited with code 3: status 5/7, 10 % done")]
    [InlineData("Search decompiled Java for System.loadLibrary(\"a\") in lib/arm64-v8a/liba.so")]
    public void Other_text_stays(string message)
    {
        LocalPaths.Hide(message).Should().Be(message);
    }
}
