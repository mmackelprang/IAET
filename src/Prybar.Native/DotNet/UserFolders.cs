using System.Text.RegularExpressions;

namespace Prybar.Native.DotNet;

/// <summary>Finds the name of a user in a path of Windows, macOS or Linux, by the folder that holds the folders of the users.</summary>
internal static partial class UserFolders
{
    /// <summary>The names of the folder at any place in a path. Windows had a translated one before version 6.</summary>
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "Users", "Users$", "Documents and Settings", "Dokumente und Einstellungen", "Documents et paramètres", "Documents et Settings", "Documenti e impostazioni",
        "Documentos y configuración", "Documentos e configurações", "Documentos e definições", "Documenten en instellingen", "Dokument och inställningar",
        "Dokumenter og innstillinger", "Dokumenter og indstillinger", "Dokumenty i ustawienia", "Dokumenty a nastavení", "Документы и настройки",
    };

    private const string DebuggerHost = ".vshost";

    /// <summary>
    /// Replaces each name of a user, also where it is another folder or the name of the file. A longer name that only holds it
    /// stays: it can be a word of its own.
    /// </summary>
    public static string WithoutNames(string path, string replacement)
    {
        // The parts of the path at even places, and what separates them at odd ones.
        var parts = Separators().Split(path);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var isUserFolder = new bool[parts.Length];
        var (first, isShare) = StartOf(parts);
        // The folders above the current one, without those that ".." leaves again.
        var above = new List<int>();
        for (var i = first; i < parts.Length - 1; i += 2)
        {
            if (parts[i] is "" or ".")
                continue;
            if (parts[i] == "..")
            {
                if (above.Count > 0)
                    above.RemoveAt(above.Count - 1);
                continue;
            }
            if (above.Count > 0 && isUserFolder[above[^1]])
            {
                names.Add(parts[i]);
                // Windows puts the domain behind the name when the folder with the name alone is there already.
                if (parts[i].IndexOf('.', StringComparison.Ordinal) is > 0 and var end)
                    names.Add(parts[i][..end]);
            }
            else
            {
                isUserFolder[i] = Names.Contains(parts[i]) || ShortName().IsMatch(parts[i]) || IsProfiles(parts, i, above) || IsHome(parts, i, above, isShare);
            }
            above.Add(i);
        }
        if (names.Count == 0)
            return path;

        for (var i = 0; i < parts.Length; i += 2)
        {
            if (!isUserFolder[i] && names.Contains(parts[i]))
                parts[i] = replacement;
        }
        var file = parts[^1];
        var dot = file.LastIndexOf('.');
        // Visual Studio ran programs in one of its own, such as ShopFill.vshost.exe.
        if (dot > 0 && !names.Contains(file[..dot]) && file[..dot].EndsWith(DebuggerHost, StringComparison.OrdinalIgnoreCase))
            dot -= DebuggerHost.Length;
        if (dot > 0 && names.Contains(file[..dot]))
            parts[^1] = replacement + file[dot..];
        return string.Concat(parts);
    }

    /// <summary>Where the path begins after a prefix such as <c>\\?\</c>, and whether it is on another computer.</summary>
    private static (int First, bool IsShare) StartOf(string[] parts)
    {
        if (parts.Length < 3 || parts[0].Length > 0 || parts[1].Length < 2)
            return (0, false);
        if (parts[2] is not ("?" or "."))
            return (0, true);
        return parts.Length > 4 && parts[4].Equals("UNC", StringComparison.OrdinalIgnoreCase) ? (6, true) : (4, false);
    }

    private static bool IsProfiles(string[] parts, int at, List<int> above) => parts[at].Equals("Profiles", StringComparison.OrdinalIgnoreCase)
        && above.Count > 0 && (parts[above[^1]].Equals("WINNT", StringComparison.OrdinalIgnoreCase) || parts[above[^1]].Equals("Windows", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// In a path with slashes, "home" is the folder of the users. In one with backslashes it can be any folder, so it only counts
    /// near the beginning, where Linux on Windows, Cygwin and file servers have it.
    /// </summary>
    private static bool IsHome(string[] parts, int at, List<int> above, bool isShare)
    {
        if (!parts[at].Equals("home", StringComparison.OrdinalIgnoreCase) && !parts[at].Equals("home$", StringComparison.OrdinalIgnoreCase))
            return false;
        if ((at == 0 || parts[at - 1][^1] == '/') && parts[at + 1][0] == '/')
            return true;
        if (isShare)
            return above.Count is 1 or 2 || (above.Count > 2 && parts[above[0]].StartsWith("wsl", StringComparison.OrdinalIgnoreCase));
        return above.Count switch
        {
            0 => at > 0,
            1 => parts[above[0]].EndsWith(':'),
            2 => parts[above[0]].EndsWith(':') && LinuxTools().IsMatch(parts[above[1]]),
            _ => false,
        };
    }

    [GeneratedRegex(@"([\\/]+)", RegexOptions.CultureInvariant)]
    private static partial Regex Separators();

    /// <summary>The short form of a long name, such as <c>DOCUME~1</c>.</summary>
    [GeneratedRegex(@"\ADO[CK]UME~[0-9]\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortName();

    [GeneratedRegex(@"\A(?:cygwin|msys)[0-9]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinuxTools();
}
