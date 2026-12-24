using System.Xml;

namespace Prybar.Specification.Facts;

/// <summary>Reads a <c>.config</c> file of .NET Framework from front to back, so that neither its size nor its depth matters.</summary>
internal sealed class XmlSettings
{
    private const string AppSettings = "appSettings";
    private const string ConnectionStrings = "connectionStrings";
    private const string Providers = "connectionStrings providers";
    private const string Startup = "startup";
    private const string ApplicationSettings = "applicationSettings";
    private const string UserSettings = "userSettings";

    private readonly SettingsList _found;
    private readonly XmlReader _reader;
    private readonly IXmlLineInfo _position;

    /// <summary>The names of the elements around the reader, from the root.</summary>
    private readonly List<string> _path = [];
    private readonly List<Setting> _runtimes = [];

    /// <summary>The settings in the element whose end is not known yet.</summary>
    private readonly List<Setting> _open = [];
    private readonly List<(string Name, int Line)> _unread = [];
    private bool _hasSettingsInOtherFile;

    // An element <setting>, whose value is in an element of its own.
    private (string Name, int Line, int Column)? _setting;
    private List<string>? _value;
    private bool _isInValue;
    private bool _hasParts;

    private XmlSettings(SettingsList found, XmlReader reader)
    {
        _found = found;
        _reader = reader;
        _position = (IXmlLineInfo)reader;
    }

    private int Line => _position.LineNumber;

    /// <summary>The reader gives the position after the sign that starts an element, counted from 1.</summary>
    private int Column => _position.LinePosition - 2;

    /// <summary>Returns why the file cannot be read, or null.</summary>
    public static string? Read(SettingsList found, string text)
    {
        // Nothing outside the text is read: no document type, no entity and no other file.
        var options = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), options);
            new XmlSettings(found, reader).Read();
            return null;
        }
        catch (XmlException ex)
        {
            // The reader gives no line for a document type that it refuses.
            if (ex.LineNumber == 0 && DocumentType(text) is var start and >= 0)
                return $"it has a document type definition (line {text.AsSpan(0, start).Count('\n') + 1}), which can name other files. Prybar does not read one, so there are no facts from this file.";
            return $"it cannot be parsed as XML (line {Math.Max(1, ex.LineNumber)}), so there are no facts from it.{(found.HasChanges ? " Hidden lines can be the reason." : "")}";
        }
    }

    /// <summary>Where the document type starts, or -1. Before it there can be comments, which can have one in them.</summary>
    private static int DocumentType(string text)
    {
        for (var at = 0; ; at++)
        {
            while (at < text.Length && char.IsWhiteSpace(text[at]))
                at++;
            var rest = text.AsSpan(at);
            if (rest.StartsWith("<!DOCTYPE", StringComparison.Ordinal))
                return at;
            var end = rest.StartsWith("<!--", StringComparison.Ordinal) ? "-->" : rest.StartsWith("<?", StringComparison.Ordinal) ? "?>" : null;
            if (end is null || text.IndexOf(end, at, StringComparison.Ordinal) is not (var found and >= 0))
                return -1;
            at = found + end.Length - 1;
        }
    }

    private void Read()
    {
        while (_reader.Read())
        {
            foreach (var setting in _open)
                setting.LastLine = Line;
            _open.Clear();
            switch (_reader.NodeType)
            {
                case XmlNodeType.Element:
                    _path.RemoveRange(_reader.Depth, _path.Count - _reader.Depth);
                    _path.Add(_reader.Name);
                    ReadElement(_reader.Depth, _reader.Name);
                    break;
                case XmlNodeType.EndElement when _reader.Depth == 3:
                    EndSetting();
                    break;
                case XmlNodeType.EndElement when _reader.Depth == 4:
                    _isInValue = false;
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace when _isInValue:
                    _value!.Add(_reader.Value);
                    break;
            }
        }
        for (var i = 0; _runtimes.Count > 1 && i < _runtimes.Count; i++)
            _runtimes[i].Limitations.Add($"Choice {i + 1} of {_runtimes.Count}. The first is preferred.");
        var names = _unread.Select(u => u.Name).Distinct(StringComparer.Ordinal).ToList();
        var note = $"it also has sections that were not read: {string.Join(", ", names.Take(20))}{(names.Count > 20 ? $" and {names.Count - 20} more" : "")}";
        foreach (var (_, line) in _unread)
            _found.Note(note, line);
    }

    private void ReadElement(int depth, string name)
    {
        if (depth == 0 && name != "configuration")
            _found.Note("it is not a settings file of .NET, because its first element is not \"configuration\"", Line);
        if (_path[0] != "configuration")
            return;
        if (depth == 1)
            StartSection(name);
        if (depth >= 1)
            NoteOtherFiles(name);
        if (depth > 4)
        {
            _hasParts |= _isInValue;
            return;
        }

        var section = depth >= 2 ? _path[1] : "";
        switch (section, depth, name)
        {
            case (AppSettings, 2, "add"):
                AddSetting(section, "key", "value");
                break;
            case (ConnectionStrings, 2, "add"):
                AddSetting(section, "name", "connectionString");
                break;
            case (AppSettings or ConnectionStrings, 2, "clear"):
                Remove(section, null);
                break;
            case (AppSettings or ConnectionStrings, 2, "remove"):
                if (_reader.GetAttribute(section == AppSettings ? "key" : "name") is not { } removed)
                    break;
                if (FactList.HasMark(removed))
                    _found.Note("it removes settings whose names are hidden, so one of the settings before them may not count", Line);
                else
                    Remove(section, $"{section}:{removed}");
                break;
            case (Startup, 2, "supportedRuntime"):
                AddRuntime();
                break;
            case (ApplicationSettings or UserSettings, 3, "setting"):
                _setting = (_reader.GetAttribute("name") ?? "", Line, Column);
                _value = null;
                _hasParts = false;
                if (_reader.IsEmptyElement)
                    EndSetting();
                break;
            case (ApplicationSettings or UserSettings, 4, "value") when _setting is not null:
                _value = [];
                _isInValue = !_reader.IsEmptyElement;
                break;
        }
    }

    private void StartSection(string name)
    {
        if (name is not (AppSettings or ConnectionStrings or Startup or ApplicationSettings or UserSettings or "configSections"))
            _unread.Add((_found.NameOf(name, Line, "a hidden name"), Line));
        if (_reader.GetAttribute("configProtectionProvider") is not null)
            _found.Note($"the section {_found.NameOf(name, Line, "in this line")} is encrypted, so its settings are not known", Line);
        if (name == AppSettings && _reader.GetAttribute("file") is { } other)
        {
            _hasSettingsInOtherFile = true;
            NoteFile(other);
        }
    }

    private void NoteOtherFiles(string name)
    {
        if (_reader.GetAttribute("configSource") is { } source)
            NoteFile(source);
        if (name == "linkedConfiguration" && _reader.GetAttribute("href") is { } link)
            NoteFile(link);
    }

    private void NoteFile(string name) =>
        _found.Note($"it also takes settings from {_found.NameOf(name, Line, "another file")}, which was not read", Line);

    private void AddSetting(string section, string keyName, string valueName)
    {
        if (_reader.GetAttribute(keyName) is not { } key || _reader.GetAttribute(valueName) is not { } value)
        {
            NoteIncomplete(Line);
            return;
        }
        var isConnection = section == ConnectionStrings;
        var provider = isConnection ? _reader.GetAttribute("providerName") : null;
        var setting = new Setting($"{section}:{key}", value, Line, Column) { IsConnection = isConnection, Provider = provider };
        if (section == AppSettings && _hasSettingsInOtherFile)
            setting.Limitations.Add(SettingsFacts.OtherFileLimit);
        Add(section, setting);
        if (!string.IsNullOrEmpty(provider))
            Add(Providers, new Setting(ProviderOf(setting.Subject), provider, Line, Column));
    }

    private static string ProviderOf(string subject) => subject + ":providerName";

    private void Remove(string section, string? subject)
    {
        _found.Remove(section, subject, Line);
        if (section == ConnectionStrings)
            _found.Remove(Providers, subject is null ? null : ProviderOf(subject), Line);
    }

    private void AddRuntime()
    {
        var value = $"{_reader.GetAttribute("version")} {_reader.GetAttribute("sku")}".Trim();
        if (value.Length == 0)
        {
            NoteIncomplete(Line);
            return;
        }
        var setting = new Setting($"{Startup}:supportedRuntime", value, Line, Column) { IsList = true };
        _runtimes.Add(setting);
        Add(Startup, setting);
    }

    private void Add(string section, Setting setting)
    {
        _open.Add(setting);
        _found.Add(section, setting);
    }

    private void EndSetting()
    {
        if (_setting is not var (name, line, column))
            return;
        _setting = null;
        _isInValue = false;
        if (name.Length == 0 || _value is null)
        {
            NoteIncomplete(line);
            return;
        }
        var value = _hasParts ? string.Join("; ", _value.Where(v => !string.IsNullOrWhiteSpace(v))) : string.Concat(_value);
        var (section, group) = (_path[1], _path[2]);
        // Checked before the text is made: one long name can be around very many settings.
        if (section.Length + group.Length + name.Length > SettingsList.MaxSubject)
        {
            _found.Note($"settings whose name has more than {SettingsList.MaxSubject} characters were left out", line);
            return;
        }
        var setting = new Setting($"{section}:{group}:{name}", value, line, column);
        if (section == UserSettings)
            setting.Limitations.Add(SettingsFacts.UserLimit);
        if (_hasParts)
            setting.Limitations.Add(SettingsFacts.PartsLimit);
        Add(section, setting);
    }

    private void NoteIncomplete(int line) => _found.Note("settings without a name or a value were left out", line);
}
