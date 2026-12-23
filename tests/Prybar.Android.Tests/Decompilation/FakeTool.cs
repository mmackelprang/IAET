namespace Prybar.Android.Tests.Decompilation;

/// <summary>Writes a small launcher script, the way jadx and apktool ship theirs.</summary>
internal static class FakeTool
{
    public static string Create(string directory, string windows, string unix)
    {
        if (OperatingSystem.IsWindows())
        {
            var bat = Path.Combine(directory, "fake.bat");
            File.WriteAllText(bat, "@echo off\r\n" + windows + "\r\n");
            return bat;
        }

        var sh = Path.Combine(directory, "fake.sh");
        File.WriteAllText(sh, "#!/bin/sh\n" + unix + "\n");
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }
}
