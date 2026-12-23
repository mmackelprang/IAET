using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Prybar.Core.Models;

namespace Prybar.Native.Electron;

/// <summary>
/// An Electron application that is not packed. Its scripts are put into one archive, so that the project holds one copy
/// with one hash, and both forms are read by the same code.
/// </summary>
public static class ElectronFolder
{
    /// <summary>The files of the unpacked application that hold scripts, and its <c>package.json</c>, in a fixed order.</summary>
    /// <param name="files">All files of the application.</param>
    /// <param name="package">The <c>package.json</c> that stands for the folder.</param>
    public static IReadOnlyList<AppFile> ScriptsOf(IEnumerable<AppFile> files, string package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var folder = package[..(package.LastIndexOf('/') + 1)];
        return files
            .Where(f => f.Path.StartsWith(folder, StringComparison.Ordinal) && (f.Path == package || HasScript(f))
                && !IsInPackage(f, package))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The content decides: a program or library with the name of a script has an analyzer of its own.</summary>
    private static bool HasScript(AppFile file) => file.Kind is AppFileKind.Script or AppFileKind.Other && ElectronAnalyzer.IsScript(file.Path);

    /// <summary>True for a script of a third-party package, which is not read.</summary>
    public static bool IsInPackage(AppFile file, string package)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(package);
        var folder = package[..(package.LastIndexOf('/') + 1)];
        return file.Path.StartsWith(folder, StringComparison.Ordinal) && HasScript(file) && ElectronAnalyzer.IsPackage(file.Path[folder.Length..]);
    }

    /// <summary>Writes the archive. The same files always give the same bytes.</summary>
    /// <param name="root">The application folder.</param>
    /// <param name="package">Path of the <c>package.json</c> in it.</param>
    /// <param name="scripts">The files to pack.</param>
    /// <param name="destination">The archive to write.</param>
    /// <param name="ct">Cancels the work.</param>
    /// <returns>Paths of scripts that could not be read or were over the size limit.</returns>
    public static IReadOnlyList<string> Pack(string root, string package, IReadOnlyList<AppFile> scripts, Stream destination, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(scripts);
        ArgumentNullException.ThrowIfNull(destination);
        var folder = package[..(package.LastIndexOf('/') + 1)];
        var left = new List<string>();
        var contents = new List<(string Name, byte[] Data)>();
        long total = 0;
        foreach (var script in scripts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (script.SizeBytes > ElectronAnalyzer.MaxScript || total + script.SizeBytes > ElectronAnalyzer.MaxScripts)
                    throw new IOException("Over the limit.");
                var data = File.ReadAllBytes(Path.Combine(root, script.Path));
                total += data.Length;
                contents.Add((script.Path[folder.Length..], data));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                left.Add(script.Path);
            }
        }
        Write(contents, destination);
        return left;
    }

    /// <summary>The SHA-256 of the archive that the folder would give now.</summary>
    public static string Hash(string root, string package, IReadOnlyList<AppFile> scripts, CancellationToken ct)
    {
        using var hash = SHA256.Create();
        using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            Pack(root, package, scripts, stream, ct);
        return Convert.ToHexStringLower(hash.Hash!);
    }

    internal static void Write(IReadOnlyList<(string Name, byte[] Data)> files, Stream destination)
    {
        var table = new Dictionary<string, object>(StringComparer.Ordinal);
        long offset = 0;
        foreach (var (name, data) in files)
        {
            var parts = name.Split('/');
            var folder = table;
            foreach (var part in parts[..^1])
            {
                if (!folder.TryGetValue(part, out var child))
                    folder[part] = child = new Dictionary<string, object>(StringComparer.Ordinal) { ["files"] = new Dictionary<string, object>(StringComparer.Ordinal) };
                folder = (Dictionary<string, object>)((Dictionary<string, object>)child)["files"];
            }
            folder[parts[^1]] = new Dictionary<string, object>(StringComparer.Ordinal) { ["size"] = data.Length, ["offset"] = offset.ToString(CultureInfo.InvariantCulture) };
            offset += data.Length;
        }
        var json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["files"] = table }, WriteOptions);
        var padded = (json.Length + 3) / 4 * 4;
        var head = new byte[16 + padded];
        BinaryPrimitives.WriteInt32LittleEndian(head, 4);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4), padded + 8);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(8), padded + 4);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(12), json.Length);
        json.CopyTo(head, 16);
        destination.Write(head);
        foreach (var (_, data) in files)
            destination.Write(data);
    }

    private static readonly JsonSerializerOptions WriteOptions = new() { MaxDepth = 1_000 };
}
