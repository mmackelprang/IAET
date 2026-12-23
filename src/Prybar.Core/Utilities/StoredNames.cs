namespace Prybar.Core.Utilities;

/// <summary>
/// Names of folders, files and settings that outlive one run. Prybar was called IAET before, and what was made then
/// is used where it is, under its former name.
/// </summary>
public static class StoredNames
{
    public const string ProjectsFolder = ".prybar-projects";
    public const string FormerProjectsFolder = ".iaet-projects";
    public const string SecretsFile = ".env.prybar";
    public const string FormerSecretsFile = ".env.iaet";
    public const string CaptureSuffix = ".prybar";
    public const string FormerCaptureSuffix = ".iaet";

    private const string SettingPrefix = "PRYBAR_";
    private const string FormerSettingPrefix = "IAET_";

    /// <summary>The folder with all projects: the one that exists, or the one to create.</summary>
    public static string FindProjectsFolder(string directory)
    {
        var folder = Path.Combine(directory, ProjectsFolder);
        var former = Path.Combine(directory, FormerProjectsFolder);
        return !Directory.Exists(folder) && Directory.Exists(former) ? former : folder;
    }

    /// <summary>A warning when projects are in both folders, because only one of them is used; else null.</summary>
    public static string? ProjectsFolderWarning(string directory)
    {
        var former = Path.Combine(directory, FormerProjectsFolder);
        return Directory.Exists(Path.Combine(directory, ProjectsFolder)) && Directory.Exists(former) && Directory.EnumerateDirectories(former).Any()
            ? $"The projects in {former} are not used, because {ProjectsFolder} is there too. Move them into {ProjectsFolder}."
            : null;
    }

    /// <summary>The name of a <c>PRYBAR_</c> setting that is set, which can be its former name, or null.</summary>
    public static string? FindSetting(string name, Func<string, string?> getEnv)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(getEnv);
        return new[] { name, FormerSettingName(name) }.FirstOrDefault(n => !string.IsNullOrWhiteSpace(getEnv(n)));
    }

    public static string FormerSettingName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.StartsWith(SettingPrefix, StringComparison.Ordinal) ? FormerSettingPrefix + name[SettingPrefix.Length..] : name;
    }
}
