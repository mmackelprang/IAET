using Prybar.Core.Models;
using Prybar.Core.Utilities;

namespace Prybar.Specification.Facts;

/// <summary>Reads the settings file of a program: the <c>.config</c> file of .NET Framework or an <c>appsettings.json</c>. Files that it names are not read.</summary>
internal static class SettingsFacts
{
    /// <summary>The value of a setting that was hidden, so that it is known to exist.</summary>
    internal const string Hidden = "hidden";

    internal const string HiddenLimit = "\"hidden\" is not the value: it was hidden, because it or another value in its lines can be a credential.";
    internal const string TwiceLimit = "The file sets it more than once. Which value counts is not known.";
    internal const string OtherFileLimit = "Another file that the settings name can replace it.";
    internal const string UserLimit = "This is the default. Each user can have another value.";
    internal const string PartsLimit = "The value has parts of its own. Only their texts are given.";

    public static FoundFacts Extract(EvidenceFile file, string text)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(text);
        var found = new SettingsList(file, text);
        var error = file.File.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? JsonSettings.Read(found, text) : XmlSettings.Read(found, text);
        return error is null ? found.ToFacts() : new FoundFacts([], [$"{file.File}: {error}"]);
    }
}

/// <summary>A setting, from the line where it starts to the one where it ends.</summary>
internal sealed class Setting(string subject, string value, int line, int column)
{
    public string Subject => subject;
    public string Value => value;

    /// <summary>Counted from 1.</summary>
    public int Line { get; } = line;

    /// <summary>Counted from 0.</summary>
    public int Column => column;
    public int LastLine { get; set; } = line;

    /// <summary>Whether its place says that it is a connection string.</summary>
    public bool IsConnection { get; init; }
    public string? Provider { get; init; }
    public bool IsRemoved { get; set; }

    /// <summary>Whether more than one of its kind is normal.</summary>
    public bool IsList { get; init; }
    public List<string> Limitations { get; } = [];
}

/// <summary>The settings of one file, in its order.</summary>
internal sealed class SettingsList(EvidenceFile file, string text)
{
    /// <summary>The names around a setting are part of its subject, so a long one would be repeated in every fact.</summary>
    internal const int MaxSubject = 500;

    /// <summary>A file can have all its settings in one line.</summary>
    internal const int MaxQuote = 300;

    private readonly FactList _facts = new();
    private readonly List<Setting> _settings = [];
    private readonly Dictionary<string, Dictionary<string, List<Setting>>> _sections = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _changed = [.. file.ChangedLines];
    private readonly string[] _lines = text.Split('\n');

    public string LineText(int line) => line >= 1 && line <= _lines.Length ? _lines[line - 1] : "";

    /// <summary>Whether lines were hidden, which can make a file unreadable.</summary>
    public bool HasChanges => _changed.Count > 0;

    public void Note(string what, int line) => _facts.NoteLine(file, what, line);

    /// <summary>A name in the file for a note, or other words for it when it can be hidden.</summary>
    public string NameOf(string name, int line, string otherwise) =>
        name.Length is 0 or > 200 || _changed.Contains(line) || FactList.HasMark(name) ? otherwise : TerminalText.Escape(name);

    public void Add(string section, Setting setting)
    {
        if (setting.Subject.Length > MaxSubject)
        {
            Note($"settings whose name has more than {MaxSubject} characters were left out", setting.Line);
            return;
        }
        _settings.Add(setting);
        // The settings of .NET do not tell capital from small letters.
        if (!_sections.TryGetValue(section, out var known))
            _sections[section] = known = new(StringComparer.OrdinalIgnoreCase);
        if (!known.TryGetValue(setting.Subject, out var same))
            known[setting.Subject] = same = [];
        same.Add(setting);
    }

    /// <summary>For <c>&lt;clear/&gt;</c>, and for <c>&lt;remove/&gt;</c> with the subject of a setting.</summary>
    public void Remove(string section, string? subject, int line)
    {
        if (!_sections.TryGetValue(section, out var known))
            return;
        List<Setting> removed;
        if (subject is null)
        {
            removed = [.. known.Values.SelectMany(s => s)];
            known.Clear();
        }
        else if (!known.Remove(subject, out removed!))
        {
            return;
        }
        if (removed.Count == 0)
            return;
        foreach (var setting in removed)
            setting.IsRemoved = true;
        Note("settings that the file removes again were left out", line);
    }

    public FoundFacts ToFacts()
    {
        var twice = _sections.Values.SelectMany(s => s.Values).Where(s => s.Count > 1).SelectMany(s => s).Where(s => !s.IsList).ToHashSet();
        foreach (var setting in _settings.Where(s => !s.IsRemoved))
        {
            if (FactList.HasMark(setting.Subject))
            {
                _facts.LeaveOut(file);
                continue;
            }
            var (value, isHidden) = ValueOf(setting);
            _facts.AddKnown(file, FactKind.Setting, setting.Subject, value, setting.Line, QuoteOf(setting), EvidenceKind.Observation,
                [.. isHidden ? [SettingsFacts.HiddenLimit] : Array.Empty<string>(), .. twice.Contains(setting) ? [SettingsFacts.TwiceLimit] : Array.Empty<string>(), .. setting.Limitations]);
        }
        return _facts.ToFacts();
    }

    private (string Value, bool IsHidden) ValueOf(Setting setting)
    {
        var isChanged = FactList.HasMark(setting.Value) || (HasChanges && Enumerable.Range(setting.Line, setting.LastLine - setting.Line + 1).Any(_changed.Contains));
        // Old programs also keep connection strings among other settings.
        var connection = setting.IsConnection || (isChanged && ConnectionText.IsOne(setting.Value)) ? ConnectionText.Describe(setting.Value, setting.Provider) : null;
        if (connection is not null)
            return (connection, FactList.HasMark(setting.Value));
        return isChanged ? (SettingsFacts.Hidden, true) : (setting.Value, false);
    }

    private string QuoteOf(Setting setting)
    {
        var line = LineText(setting.Line);
        var trimmed = line.Trim();
        if (trimmed.Length <= MaxQuote)
            return trimmed;
        var start = Math.Clamp(setting.Column, 0, line.Length);
        var end = Math.Min(start + MaxQuote, line.Length);
        if (char.IsHighSurrogate(line[end - 1]))
            end--;
        return line[start..end].Trim();
    }
}
