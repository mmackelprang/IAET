namespace Prybar.Cli.Tests;

/// <summary>A test that takes away the right to read a file, which has no effect on the administrator of a Unix system.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class UnreadableFileFactAttribute : FactAttribute
{
    public UnreadableFileFactAttribute()
    {
        if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
            Skip = "The administrator can read every file.";
    }
}

/// <summary>A test about something that only Windows does. Elsewhere it is reported as skipped, not as passed.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Only on Windows.";
    }
}
