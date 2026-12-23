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
