using System.Text.RegularExpressions;

namespace Prybar.Export.Generators;

internal static partial class SecretRedactor
{
    /// <summary>One text in code: where it is without its quotes, and what it says.</summary>
    /// <param name="Start">Position of its first character.</param>
    /// <param name="End">Position of the closing quote.</param>
    /// <param name="Value">The text. Texts that follow each other without an operator are one.</param>
    /// <param name="IsFormat">Whether it is a C# text with parts in braces that the program fills in.</param>
    private sealed record Literal(int Start, int End, string Value, bool IsFormat)
    {
        /// <summary>The texts that it is put together from, as in <c>"a" + "b"</c>; empty when it is only one.</summary>
        public IReadOnlyList<Literal> Parts { get; init; } = [];
    }

    /// <summary>
    /// Finds texts that code assigns to, compares with, or passes next to a name that <see cref="SecretNames"/> calls
    /// secret. It knows no language: it only follows brackets and a few operators that C#, C and JavaScript share, so
    /// it also reads one line or a part that was cut. Each token is looked at once.
    /// </summary>
    private sealed class CodeNames(List<(int Start, int End)> secrets, ISet<string>? found, bool isTraffic = false)
    {
        /// <summary>What is inside one pair of brackets.</summary>
        private sealed class Frame
        {
            public char Open { get; init; }

            /// <summary>The method or type before a round bracket, or the list before a square one.</summary>
            public string? Callee { get; init; }

            /// <summary>What the method is called on.</summary>
            public string? Receiver { get; init; }
            public Literal? ReceiverText { get; init; }
            public bool IsNew { get; init; }
            public bool IsAttribute { get; init; }

            /// <summary>Whether it is an element of a list: <c>{ "name", "value" }</c>.</summary>
            public bool IsElement { get; init; }

            /// <summary>The name that every value in here belongs to.</summary>
            public string? Base { get; init; }

            /// <summary>The name that an object belongs to, as in <c>token = {live: "x"}</c>.</summary>
            public string? Owner { get; init; }

            /// <summary>The value that a <c>switch</c> compares.</summary>
            public string? Switch { get; init; }

            public string? Assigned { get; set; }
            public string? Compared { get; set; }

            /// <summary>The name that was read last.</summary>
            public string? Last { get; set; }
            public string? BeforeLast { get; set; }
            public string? BeforeType { get; set; }
            public string? SwitchNext { get; set; }
            public bool NewNext { get; set; }
            public Literal? Compare { get; set; }

            /// <summary>Whether a number was compared last, as in <c>void 0 === x</c>.</summary>
            public bool IsDefault { get; set; }
            public Literal? LastText { get; set; }

            /// <summary>Texts in attributes such as DefaultValue, which belong to the name that is declared next.</summary>
            public List<Literal> Defaults { get; } = [];

            public int Tokens { get; set; }
            public Literal? Text { get; set; }
            public int Count { get; set; }
            public Literal? FirstText { get; set; }
            public string? PreviousName { get; set; }
            public Literal? PreviousText { get; set; }
            public List<(int Index, Literal Text)> Texts { get; } = [];
        }

        private readonly List<Frame> _frames = [new Frame { Open = '{' }];
        private Frame _in = new() { Open = '{' };
        private char _before;

        /// <summary>Whether the last closed bracket belongs to an attribute.</summary>
        private bool _wasAttribute;

        /// <summary>Whether the last text is a secret. Then a text that is added to it with "+" is a part of it.</summary>
        private bool _wasSecret;
        private bool _isAdded;

        public void Word(string word)
        {
            var isMember = _before == '.';
            if (Keywords.Contains(word))
            {
                switch (word)
                {
                    case "new":
                        _in.NewNext = true;
                        break;
                    case "is":
                        _in.Compared = _in.Last;
                        break;
                    case "case":
                        _in.Compared = _in.Switch;
                        break;
                    case "return" or "else" or "when" or "throw" or "yield":
                        (_in.Compared, _in.Last) = (null, null);
                        break;
                    case "switch":
                        (_in.SwitchNext, _in.Last) = (_in.Last, "switch");
                        break;
                }
                // "string x" is a declaration, and "string.Equals" has no receiver of interest.
                if (word is not ("switch" or "is" or "or" or "not" or "and" or "case"))
                    (_in.BeforeLast, _in.Last) = (null, null);
                _before = 'a';
                return;
            }
            _in.Tokens++;
            // passwordBox.Text and password.Value are the password.
            if (!isMember || _in.Last is null || !Contents.Contains(word))
                (_in.BeforeLast, _in.Last) = (isMember ? _in.Last : null, word);
            _before = 'a';
        }

        public void Text(Literal text)
        {
            EndComparison();
            var isAdded = _isAdded && _before == '+';
            var before = _in.LastText;
            if (isAdded && _in.Tokens == 1 && _in.Text is { } first)
            {
                // Long lists of texts are data, and joining them again and again takes time.
                _in.Text = first.Value.Length > DecisionLength ? null : first with
                {
                    Value = first.Value + text.Value,
                    IsFormat = first.IsFormat || text.IsFormat,
                    Parts = [.. first.Parts.Count == 0 ? [first] : first.Parts, text],
                };
                _in.Tokens += _in.Text is null ? 1 : 0;
            }
            else
            {
                _in.Tokens++;
                _in.Text = _in.Tokens == 1 ? text : null;
            }
            _in.LastText = text;
            if (isAdded && _wasSecret)
                Add(text);
            else if (isTraffic && isAdded && _before == '+' && EndsWithName().Match(before?.Value ?? "") is { Success: true } name && Check(name.Groups["name"].Value, text))
                _wasSecret = true; // "/a?token=" + "x"
            else
                _wasSecret = Check(_in.Compared ?? _in.Assigned, text) || (_in.Owner is not null && SecretValues.IsUnusualWord(text.Value) && Check(_in.Owner, text));
            _in.Last = null;
            _before = '"';
        }

        /// <summary>Reads an operator or bracket and returns its length.</summary>
        public int Symbol(string code, int at)
        {
            var c = code[at];
            var next = at + 1 < code.Length ? code[at + 1] : '\0';
            if (c == '.' || (c == '-' && next == '>') || (c == ':' && next == ':') || (c == '?' && next == '.'))
            {
                _before = _before == '"' ? '\'' : '.';
                return c == '.' ? 1 : 2;
            }
            if (char.IsDigit(c))
            {
                _in.Tokens += _before == '0' ? 0 : 1;
                (_in.Last, _in.BeforeLast, _in.Text, _before) = (null, null, null, '0');
                return 1;
            }
            if (c is '$' or '@' or '#' or '\\')
                return 1;
            if (c != '(')
                EndComparison();
            var length = 1;
            switch (c)
            {
                case '=' when next == '=':
                case '!' when next == '=':
                    _in.IsDefault = isTraffic && _before == '0';
                    _in.Compared = _in.Last;
                    _in.Compare = _before == '"' ? _in.LastText : null;
                    length = at + 2 < code.Length && code[at + 2] == '=' ? 3 : 2;
                    break;
                case '=' when _before is '<' or '>' && next != '>':
                    break;
                case '=':
                    // "name" => "value" chooses a text by another one, and says nothing about what it is.
                    // So does Kind.Password => "value".
                    // const {password: p = "x"} = y
                    if (isTraffic && next != '>' && _in is { Open: '{', Tokens: 1, Assigned: not null } && _before == 'a')
                        _in.Compared = null;
                    else if (next != '>' || (_in.Last is not null && _in.BeforeLast is null))
                        (_in.Assigned, _in.Compared) = (_in.Last ?? _in.Base, null);
                    Declare();
                    length = next == '>' ? 2 : 1;
                    break;
                case '<':
                    _in.BeforeType = _in.Last;
                    break;
                case '>' when next == '(':
                    _in.Last = _in.BeforeType;
                    break;
                case '?':
                    // a.password ?? "x", and what compilers make of a default: void 0 === password ? "x" : password
                    if (isTraffic && (next == '?' || _in.IsDefault))
                        Default();
                    (_in.Compared, _in.IsDefault) = (null, false);
                    length = next == '?' ? 2 : 1;
                    break;
                case ':':
                    if (_in.Tokens == 1 && _in.Open is '(' or '{' && (_in.Last ?? _in.Text?.Value) is { } name && _before is 'a' or '"')
                        (_in.Assigned, _in.Tokens, _in.Text) = (name, 0, null);
                    else if (_in.Open == '{' && _in.Switch is not null)
                        _in.Assigned = _in.Base;
                    (_in.Compared, _in.Last) = (null, null);
                    break;
                case '&' when next == '&':
                case '|' when next == '|':
                    if (isTraffic && c == '|')
                        Default();
                    (_in.Compared, _in.Last, length) = (null, null, 2);
                    break;
                case ',':
                    EndPart();
                    break;
                case ';':
                    Declare();
                    EndStatement();
                    break;
                case '(' or '[' or '{':
                    Open(c, isTraffic && c == '{' && _before == '=' && TextInBraces().IsMatch(code.AsSpan(at, Math.Min(code.Length - at, MaxExpression))));
                    break;
                case ')' or ']' or '}':
                    Close(c);
                    return 1;
            }
            _isAdded = c == '+' && _before == '"';
            _before = c;
            return length;
        }

        public void End()
        {
            while (_frames.Count > 1 || _in.Tokens > 0)
            {
                EndPart();
                EndCall();
                if (_frames.Count == 1)
                    break;
                Pop();
            }
        }

        private void Pop()
        {
            _in = _frames[^2];
            _frames.RemoveAt(_frames.Count - 1);
        }

        /// <summary>In <c>process.env.API_KEY || "x"</c>, the text is a value of the name before it.</summary>
        private void Default()
        {
            if (_in.Last is { } name && SecretNames.Of(name) == NameKind.Secret)
                _in.Assigned = name;
        }

        /// <summary>The nearest name around a bracket that can be the one of a secret.</summary>
        private string? OwnerOf(string? name) =>
            !isTraffic || _before is not ('=' or ':' or '[' or ',') ? null
            : name is not null && SecretNames.Of(name, isParameter: true) != NameKind.Ordinary ? name : _in.Owner;

        /// <param name="isValue">Whether the bracket holds only a text, as in <c>password={"x"}</c>.</param>
        private void Open(char c, bool isValue = false)
        {
            if (_frames.Count == 1 && _frames[0] != _in)
                _frames[0] = _in;
            var value = _in.Compared ?? _in.Assigned;
            Frame frame;
            if (c == '(')
            {
                var isCall = _before == 'a' || _before == '>';
                var callee = isCall ? _in.Last : null;
                frame = new Frame
                {
                    Open = c,
                    Callee = callee,
                    Receiver = isCall ? _in.BeforeLast : null,
                    ReceiverText = isCall && callee is not null && Comparers.Contains(callee) ? _in.LastText : null,
                    IsNew = _in.NewNext,
                    IsAttribute = _in.IsAttribute,
                    Base = callee is null ? value
                        : callee is "Equals" or "CompareTo" or "SequenceEqual" && _in.BeforeLast is not null ? _in.BeforeLast
                        : PassedOn.Contains(callee) ? value : null,
                };
            }
            else if (c == '[')
            {
                var isAttribute = _before is '\0' or '{' or '}' or ';' or '(' or ',' || (_before == ']' && _wasAttribute);
                frame = new Frame { Open = c, Callee = _in.Last, IsAttribute = isAttribute, IsNew = _in.NewNext, Base = isTraffic && _before is '=' or ':' ? value : null, Owner = OwnerOf(value) };
            }
            else
            {
                Declare();
                frame = new Frame
                {
                    Open = c,
                    Callee = _in.Last,
                    IsElement = _in.Open == '{' && _before is '{' or ',' or '\0',
                    Base = _before == ']' || isValue ? value : null,
                    Owner = OwnerOf(value),
                    Switch = _in.SwitchNext,
                };
                _in.SwitchNext = null;
            }
            frame.Assigned = frame.Base;
            _in.NewNext = false;
            _in.Tokens++;
            _in.Text = null;
            _frames.Add(frame);
            _in = frame;
        }

        private void Close(char c)
        {
            var open = c == ')' ? '(' : c == ']' ? '[' : '{';
            // In a part of a program, some brackets have no partner.
            if (_frames.Count > 1 && _in.Open != open && _frames[^2].Open == open)
            {
                EndPart();
                Pop();
            }
            if (_frames.Count == 1 || _in.Open != open)
            {
                EndStatement();
                _before = c;
                return;
            }
            var last = _in.Last;
            EndPart();
            EndCall();
            var closed = _in;
            Pop();
            switch (c)
            {
                case ')':
                    if (closed.Callee == "switch")
                        _in.SwitchNext = last;
                    if (closed.IsAttribute && closed.Callee?.StartsWith("Default", StringComparison.Ordinal) == true)
                        AddDefaults(closed.Texts.Select(t => t.Text));
                    (_in.BeforeLast, _in.Last) = (null, closed.Callee ?? last);
                    break;
                case ']':
                    _wasAttribute = closed.IsAttribute;
                    if (closed.IsAttribute)
                    {
                        AddDefaults(closed.Defaults);
                        (_in.Last, _in.Tokens) = (null, 0);
                    }
                    else
                    {
                        _in.Last = closed.Count == 1 && closed.FirstText is { } key && !closed.IsNew ? key.Value : closed.Callee;
                    }
                    break;
                default:
                    if (_in.Open == '{')
                        EndStatement();
                    _in.Last = closed.Callee;
                    break;
            }
            _before = c;
        }

        /// <summary>After <c>"x" == </c> the name comes second.</summary>
        private void EndComparison()
        {
            if (_in.Compare is { } text && _before != '=')
            {
                Check(_in.Last, text);
                _in.Compare = null;
            }
        }

        private void EndStatement()
        {
            EndPart();
            (_in.Count, _in.FirstText, _in.PreviousName, _in.PreviousText, _in.Last, _in.BeforeLast, _in.NewNext) = (0, null, null, null, null, null, false);
            _in.Texts.Clear();
        }

        /// <summary>Ends an argument or element.</summary>
        private void EndPart()
        {
            if (_in.Tokens > 0)
            {
                var text = _in.Tokens == 1 ? _in.Text : null;
                if (text is not null)
                {
                    if (_in.Open == '(' && _in.Count > 0 && !(_in.Callee is not null && (TextMethods.Contains(_in.Callee) || Changer().IsMatch(_in.Callee))))
                        CheckPair(_in.PreviousText, _in.PreviousName, text);
                    else if (_in.IsElement && _in.Count == 1)
                        _in.PreviousText = text;
                    if (_in.Texts.Count < 16)
                        _in.Texts.Add((_in.Count, text));
                }
                else if (_in.Open == '(' && _in.PreviousText is { } first && _in.Callee is not null && Comparers.Contains(_in.Callee))
                {
                    Check(_in.Last, first);
                }
                if (_in.Count == 0)
                    _in.FirstText = text;
                // SR.PasswordTooShort is a message about it.
                if (!_in.IsElement)
                    (_in.PreviousText, _in.PreviousName) = (text, text is null && _in.BeforeLast is not ("SR" or "Resources" or "Strings" or "Messages") ? _in.Last : null);
                _in.Count++;
            }
            (_in.Tokens, _in.Text, _in.Last, _in.BeforeLast, _in.Compared, _in.Assigned, _in.NewNext) = (0, null, null, null, null, _in.Base, false);
        }

        private void EndCall()
        {
            if (_in.IsElement && _in is { Count: 2, FirstText: { } key, PreviousText: { } value })
                CheckPair(key, null, value);
            if (_in.Open != '(' || _in.Callee is not { } callee)
                return;
            if (_in.ReceiverText is { } receiver && _in.PreviousName is { } other)
                Check(other, receiver);
            if (_in.Texts.Count == 0)
                return;
            // new NetworkCredential("user", "password", "domain")
            if (_in.IsNew && callee.TrimEnd('s').EndsWith("Credential", StringComparison.Ordinal))
            {
                var index = Math.Min(_in.Count - 1, callee.Contains("ClientSecret", StringComparison.Ordinal) ? 2 : 1);
                foreach (var (_, text) in _in.Texts.Where(t => t.Index == index))
                    Check("password", text);
            }
            else if (Setter().Match(callee) is { Success: true } setter && _in.Texts[^1] is var (last, given) && last == _in.Count - 1
                && SecretNames.WordsOf(callee[setter.Length..]).Count <= MaxNameWords)
            {
                Check(callee[setter.Length..], given);
            }
        }

        /// <summary>The number is limited, because each bracket around them hands them on.</summary>
        private void AddDefaults(IEnumerable<Literal> texts) => _in.Defaults.AddRange(texts.Take(16 - _in.Defaults.Count));

        /// <summary>Gives the defaults in attributes to the name that the code declares now.</summary>
        private void Declare()
        {
            if (_in.Defaults.Count == 0)
                return;
            foreach (var text in _in.Defaults)
                Check(_in.Last, text);
            _in.Defaults.Clear();
        }

        /// <summary>A name and a value that are passed side by side.</summary>
        private void CheckPair(Literal? key, string? name, Literal text)
        {
            if (key is not null ? !key.IsFormat && KeyName().IsMatch(key.Value) : name is not null && SecretNames.WordsOf(name).Count <= MaxNameWords)
                Check(key?.Value ?? name, text);
        }

        /// <summary>A longer name is a statement: <c>IssuerRequiresPrivateKey</c>.</summary>
        private const int MaxNameWords = 4;

        private bool Check(string? name, Literal text)
        {
            if (name is null || !IsSecretInCode(name, text, isTraffic))
                return false;
            foreach (var part in text.Parts)
                Add(part);
            if (text.Parts.Count == 0)
                Add(text);
            return true;
        }

        private void Add(Literal text)
        {
            secrets.Add((text.Start, text.End));
            found?.Add(text.Value);
        }
    }

    private static HashSet<string> Set(string words) => new(words.Split(' '), StringComparer.Ordinal);

    private static readonly HashSet<string> Keywords = Set(
        "new is case return else when throw yield switch or not and await const string var public private protected internal static readonly "
        + "override virtual abstract sealed required ref out in params async int bool char byte object void let function if while for foreach using lock unsigned long");

    /// <summary>Members that hold what the object before them stands for.</summary>
    private static readonly HashSet<string> Contents = Set("Text Value Content DefaultValue InitialValue Default value text ToString Trim ToLower ToUpper ToLowerInvariant ToUpperInvariant");

    private static readonly HashSet<string> Comparers = Set("Equals Compare CompareOrdinal CompareTo SequenceEqual FixedTimeEquals strcmp stricmp _stricmp strcasecmp strncmp strncasecmp _strcmpi wcscmp _wcsicmp wcsicmp wcsncmp memcmp lstrcmpA lstrcmpW lstrcmpiA lstrcmpiW");

    /// <summary>Methods whose result still holds the text that they get.</summary>
    private static readonly HashSet<string> PassedOn = Set("GetBytes FromBase64String FromHexString Concat SecureString ToSecureString ToCharArray AsSpan String strdup _strdup wcsdup Decrypt Unprotect Decode");

    /// <summary>Methods that search, change or print a text: the texts that they get after it are not its value.</summary>
    private static readonly HashSet<string> TextMethods = Set(
        "Replace Split Join IndexOf LastIndexOf StartsWith EndsWith Contains Substring Trim TrimStart TrimEnd Format Concat WriteLine Write AppendLine AppendFormat "
        + "Log LogError LogWarning LogInformation LogDebug LogTrace printf fprintf sprintf snprintf IsMatch Match Matches strstr strchr strtok strspn strcspn");

    [GeneratedRegex(@"(?:^|[?&;\s])(?<name>[A-Za-z][\w.\-]{0,60})=$", Options, TimeLimit)]
    private static partial Regex EndsWithName();

    [GeneratedRegex("Replace|Substitute|Mask|Redact", Options, TimeLimit)]
    private static partial Regex Changer();

    /// <summary>A name that ends with one of these stands for something about the secret, not for the secret.</summary>
    private static readonly HashSet<string> CodeDescriptions = Set(
        "prompt caption message tooltip hint watermark char chars character property column command option argument switch flag file files filename folder directory extension "
        + "prefix suffix separator format pattern regex template resource entry section service services manager provider store factory handler builder dialog window page view "
        + "button label control event feature variable environment element attribute tag node xpath query sql table schema state action result reader writer validator "
        + "set attempt question filter exception agreement request response options configuration config args handle missing mismatch failed error constant constants descriptor parser convention namespace assembly");

    /// <summary>A name that starts with one of these is a part of a page, or says yes or no.</summary>
    private static readonly HashSet<string> OtherStarts = Set("label lbl btn button link is has can cannot allow enable disable require requires show hide remember");

    /// <summary>Words that make a secret of any text. The others, as in <c>token</c> and <c>authentication</c>, also name parts of a language or a kind.</summary>
    private static readonly HashSet<string> StrongWords = Set("password passwords passwd pwd pw passphrase passcode secret secrets mnemonic pswd psw passwrd paswd pword psk pincode privkey cvv cvc");

    private static readonly HashSet<string> TokenOwners = Set("access refresh api auth oauth bearer admin client session csrf xsrf user app service bot id security sso");

    [GeneratedRegex("^(?:Set|With|Use|Add|Change|Update|Put|Store|Save|set_?|use_?|add_?)(?=[A-Z_a-z])", Options)]
    private static partial Regex Setter();

    /// <summary>Words that make a sentence of several words, which a pass phrase seldom has.</summary>
    [GeneratedRegex(@"\b(?:your|the|a|an|is|are|was|not|must|for|to|please|enter|invalid|missing|no|of|cannot|can|be|required|with|confirm|should|does|has|have|this|that|from|failed|could|will)\b", Options | RegexOptions.IgnoreCase, TimeLimit)]
    private static partial Regex SentenceWord();

    /// <summary>Whether code that gives this text to this name shows a secret.</summary>
    /// <param name="isTraffic">A script that a server sends can have the token of this session in it, however short.</param>
    private static bool IsSecretInCode(string name, Literal literal, bool isTraffic = false)
    {
        var words = SecretNames.WordsOf(name);
        var kind = SecretNames.Of(name, isParameter: isTraffic);
        // A userSecretsId names a file.
        if (kind is not (NameKind.Secret or NameKind.Unsure) || (words is [.., var kindOfId, "id"] && kindOfId is not ("session" or "sess")) || CodeDescriptions.Contains(words[^1]) || OtherStarts.Contains(words[0]) || name == "accesskey"
            // The parts of a connection string say more than the one that is a secret, which has a name of its own.
            || words is [.., "connection", "string" or "strings"])
            return false;

        var value = literal.Value.Trim();
        if (literal.IsFormat && value.Length <= DecisionLength)
            value = Hole().Replace(value, string.Empty).Trim();
        if (value.Length == 0 || !value.Any(char.IsLetterOrDigit))
            return false;
        if (value.Length <= DecisionLength && ((isTraffic ? SecretValues.IsNoValue(value) : IsPlaceholder(value)) || AlgorithmOrShortcut().IsMatch(value) || SecretNames.IsNameFor(name, value) || AuthScheme().IsMatch(value) || NumberOrHeader().IsMatch(value) || IsIdentifier(value)))
            return false;
        // Web addresses are searched for their own secrets.
        if (value.Contains("://", StringComparison.Ordinal) || value.StartsWith("urn:", StringComparison.Ordinal) || value.StartsWith(Mark, StringComparison.Ordinal))
            return false;
        if (kind == NameKind.Unsure)
            return isTraffic ? SecretValues.IsSecret(kind, value) : SecretValues.IsLongRandom(value);
        var isStrong = words.Exists(StrongWords.Contains) || (words is [.., var owner, "token" or "tokens"] && TokenOwners.Contains(owner)) || HasSecretKey(words);
        if (!isStrong)
            return isTraffic
                ? SecretValues.LooksRandom(value.TrimStart('/', '<', '>')) || (SecretValues.IsUnusualWord(value) && SecretNames.Of(value) == NameKind.Ordinary)
                : SecretValues.LooksRandom(value) && SecretNames.Of(value) == NameKind.Ordinary;
        return !IsMessage(value);
    }

    /// <summary>As in apiKey and privateKeyPem, but not in authenticationSchemesKey.</summary>
    private static bool HasSecretKey(List<string> words)
    {
        for (var i = 1; i < words.Count; i++)
        {
            if (words[i] is "key" or "keys" && SecretNames.Of(words[i - 1] + "Key") == NameKind.Secret)
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"^-{0,2}[A-Za-z_](?:[A-Za-z0-9_.\-]|:(?!:)){0,100}$", Options, TimeLimit)]
    private static partial Regex KeyName();

    /// <summary>A dotted name as in <c>Switch.Vendor.UseNewKeys</c>, or a name of something about a secret, as in <c>Login_NoPasswordTextBox</c>.</summary>
    private static bool IsIdentifier(string value) =>
        DottedName().IsMatch(value)
        || (value.All(c => char.IsAsciiLetter(c) || c == '_') && SecretNames.WordsOf(value) is { Count: > 2 } words && (words[^1] is "text" or "box" || CodeDescriptions.Contains(words[^1])));

    [GeneratedRegex(@"^[A-Z][A-Za-z]{1,60}(?:\.[A-Z][A-Za-z]{1,60}){2,10}$|^[a-z]+(?:_[a-z]+){0,5}\.(?:password|secret|token|key)$", WholeValue)]
    private static partial Regex DottedName();

    /// <summary>A version, an object identifier such as 1.2.840.113549, the name of a header, or an algorithm such as AES_256_CBC.</summary>
    [GeneratedRegex(@"^(?:[0-9]{1,9}(?:\.[0-9]{1,9}){2,20}|[Xx]-[A-Za-z]{1,30}(?:-[A-Za-z]{1,30}){0,5}|[A-Z0-9_-]{0,40}(?:AES|SHA|HMAC|CBC|GCM|RSA)[_-][A-Z0-9_-]{0,40})$", WholeValue)]
    private static partial Regex NumberOrHeader();

    /// <summary>What a program shows to people: "Password:", "Enter your password", "The password is wrong."</summary>
    private static bool IsMessage(string value)
    {
        var text = value.Length > DecisionLength ? value[..DecisionLength] : value;
        if (text[^1] == ':' && text.AsSpan(0, text.Length - 1).IndexOfAnyExcept(LettersAndSpace) < 0)
            return true;
        if (!text.Contains(' ', StringComparison.Ordinal))
            return false;
        return SentenceWord().IsMatch(text) && (AnyKeyword().IsMatch(text) || value[^1] is '.' or ':' or '?' or '!' || value.Length > DecisionLength);
    }

    private static readonly System.Buffers.SearchValues<char> LettersAndSpace = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz -");

    [GeneratedRegex(@"\{[^{}""]*\}", Options, TimeLimit)]
    private static partial Regex Hole();

    [GeneratedRegex(@"^\{[^{}""]*\}?$", WholeValue)]
    private static partial Regex OnlyHole();

    [GeneratedRegex("^(?:Bearer|Basic|Digest|Negotiate|NTLM|Kerberos|ApiKey|OAuth|Windows|Forms)$", WholeValue | RegexOptions.IgnoreCase)]
    private static partial Regex AuthScheme();
}
