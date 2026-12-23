using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Native;
using Prybar.Native.DotNet;

namespace Prybar.Cli.Commands;

/// <summary>Looks for a text in the C# source that <c>native analyze --app</c> stored, line by line.</summary>
/// <param name="projectDirectory">The project.</param>
/// <param name="binaries">The files whose source is searched.</param>
/// <param name="query">The text to look for.</param>
/// <param name="hide">Hides credentials in a whole file: what a text is can stand in the line before or after it.</param>
internal sealed class SourceSearch(string projectDirectory, IReadOnlyList<NativeBinaryInfo> binaries, string query, Func<string, string> hide)
{
    internal const int MaxHits = 1_000;
    private const int MaxLine = 200;
    private const long MaxFile = 8 * 1024 * 1024;

    private readonly List<string> _gaps = [];

    /// <summary>What was not searched. Complete once <see cref="Find"/> has ended.</summary>
    public IReadOnlyList<string> Gaps => _gaps;

    public IEnumerable<(string Binary, string Kind, string Value)> Find(CancellationToken ct)
    {
        var hits = 0;
        var root = Path.GetFullPath(Path.Combine(projectDirectory, DotNetAnalyzer.SourceFolder));
        foreach (var binary in binaries.Where(b => b.SourceFolder is not null).DistinctBy(b => b.SourceFolder))
        {
            var name = Path.GetFileName(binary.Path);
            var folder = Path.GetFullPath(Path.Combine(projectDirectory, binary.SourceFolder!));
            // The path comes from a file that can be edited or shared.
            if (!AppInventoryScanner.IsInside(root, folder) || !Directory.Exists(folder))
            {
                _gaps.Add($"{name}: its C# source is not in the project any more, so it was not searched.");
                continue;
            }
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.cs", SearchOption.AllDirectories).OrderBy(f => f.FullName, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(folder, file.FullName).Replace('\\', '/');
                if (file.Length > MaxFile)
                {
                    _gaps.Add($"{name}: {relative} is too large, so it was not searched.");
                    continue;
                }
                var source = File.ReadAllText(file.FullName);
                if (!source.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                var lines = source.Split('\n');
                var shown = hide(source).Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    if (!lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (hits++ == MaxHits)
                    {
                        _gaps.Add($"the search of the C# source ended after {MaxHits} lines. Search the folder {DotNetAnalyzer.SourceFolder} of the project for the rest.");
                        yield break;
                    }
                    yield return (name, "source", $"{relative}:{i + 1}: {ShortText.Of((shown.Length == lines.Length ? shown[i] : hide(lines[i])).TrimEnd('\r'), MaxLine)}");
                }
            }
        }
    }
}
