namespace Prybar.Core.Models;

/// <summary>
/// What the <c>package.json</c> of an Electron application states about it. The author wrote it, and nothing checks it.
/// </summary>
public sealed record PackageManifest
{
    public string? Name { get; init; }
    public string? Version { get; init; }
    public string? Description { get; init; }

    /// <summary>The script that starts first.</summary>
    public string? Main { get; init; }

    /// <summary>The packages it is built from, without those that only development needs.</summary>
    public IReadOnlyList<PackageDependency> Dependencies { get; init; } = [];

    /// <summary>How many there are; more than <see cref="Dependencies"/> holds when that list was cut.</summary>
    public int DependencyTotal { get; init; }
}

/// <param name="Name">Name of the package.</param>
/// <param name="Version">The version or range that the application asks for.</param>
public sealed record PackageDependency(string Name, string Version);
