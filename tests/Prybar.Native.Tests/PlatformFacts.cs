namespace Prybar.Native.Tests;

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

/// <summary>A test about something that Windows does not have.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "Not on Windows.";
    }
}

/// <summary>A test with a link to a file. Windows lets only some users create one; for others it is reported as skipped.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class FileLinkFactAttribute : FactAttribute
{
    public FileLinkFactAttribute()
    {
        var link = Path.Combine(Path.GetTempPath(), "prybar-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.CreateSymbolicLink(link, "nothing");
            File.Delete(link);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Skip = "This user cannot create links.";
        }
    }
}

/// <inheritdoc cref="WindowsFactAttribute"/>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Only on Windows.";
    }
}
