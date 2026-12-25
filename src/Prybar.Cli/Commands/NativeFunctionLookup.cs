using System.Buffers;
using System.Text;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Export;
using Prybar.Native;
using Prybar.Native.Zword;

namespace Prybar.Cli.Commands;

/// <summary>
/// Builds function dossiers for <c>prybar native function</c>: what knowledge stores, plus what zword answers on demand
/// for the parts that are not stored. Every part names the engine it came from.
/// </summary>
/// <param name="projectDirectory">The project.</param>
/// <param name="zword">Runs zword; null when it is not available.</param>
/// <param name="zwordMissing">Why it is not.</param>
/// <param name="timeout">For one zword command.</param>
/// <param name="hide">Hides credentials, given what a text is and the text, as <see cref="Export.TrafficRedactor.RedactFound"/> does.</param>
internal sealed class NativeFunctionLookup(string projectDirectory, IZwordRunner? zword, string? zwordMissing, TimeSpan timeout, Func<string, string, string>? hide = null)
{
    private readonly List<string> _notes = [];
    private readonly List<string> _misses = [];
    private readonly Dictionary<string, ZwordClient?> _clients = new(StringComparer.Ordinal);

    /// <summary>Why something could not be looked up.</summary>
    public IReadOnlyList<string> Notes => _notes;

    /// <summary>One line per searched binary without a match, saying whether that settles the question.</summary>
    public IReadOnlyList<string> Misses => _misses;

    /// <summary>Whether the name is one of a .NET type, whose source the misses name.</summary>
    public bool IsType { get; private set; }

    public async Task<IReadOnlyList<string>> FindAsync(IReadOnlyList<NativeBinaryInfo> binaries, string nameOrAddress, string? binaryFilter, CancellationToken ct)
    {
        var dossiers = new List<string>();
        foreach (var binary in binaries.Where(b => binaryFilter is null || Path.GetFileName(b.Path).Equals(binaryFilter, StringComparison.OrdinalIgnoreCase)))
        {
            // Without stored functions zword can still answer when it could at least read the file.
            var fromZword = (NativeBinaryAnalyzer.FunctionEngine(binary) ?? binary.Providers.FirstOrDefault(p => p == "zword")) == "zword";
            var (stored, stubs) = StoredMatches(binary, nameOrAddress);
            if (stored.Count > 1)
            {
                dossiers.Add(RenderList(binary, nameOrAddress, stored, stubs, hide));
                continue;
            }
            foreach (var function in stored)
            {
                // Engines can place an image at different base addresses, so a Ghidra function is asked for by name.
                ZwordFunctionAnswer? answer = null;
                if (fromZword || function.Pseudocode is null)
                    (answer, _) = await AskAsync(binary, fromZword ? function.EntryAddress : function.Name, reportUnknownFunction: true, ct).ConfigureAwait(false);
                dossiers.Add(Render(binary, function, answer, hide));
            }
            if (stored.Count > 0)
                continue;

            var types = DotNetTypeSource.Find(projectDirectory, binary, nameOrAddress, ct);
            if (types.Count > 0)
            {
                IsType = true;
                _misses.AddRange(types);
                continue;
            }

            // The stored list can be truncated, and an address inside a function matches no stored start.
            var (found, zwordAnswered) = fromZword
                ? await AskAsync(binary, ToAddress(nameOrAddress), reportUnknownFunction: false, ct).ConfigureAwait(false)
                : (null, false);
            if (found is not null)
                dossiers.Add(Render(binary, binary.Functions.FirstOrDefault(f => HasAddress(f, found.Address)), found, hide));
            else
                _misses.Add(DescribeMiss(binary, nameOrAddress, fromZword, zwordAnswered));
        }
        return dossiers;
    }

    /// <summary>
    /// The stored functions with this address, or else with this short or full name. Capitals only count when a name fits
    /// exactly. A stub that jumps to one of these functions is returned apart, because a debug build has one for nearly
    /// every function. A stub of any other function is a match of its own.
    /// </summary>
    private static (List<NativeFunction> Functions, List<NativeFunction> Stubs) StoredMatches(NativeBinaryInfo binary, string nameOrAddress)
    {
        var atAddress = binary.Functions.Where(f => HasAddress(f, nameOrAddress)).ToList();
        if (atAddress.Count > 0)
            return (atAddress, []);
        var named = Named(StringComparison.Ordinal);
        if (named.Count == 0)
            named = Named(StringComparison.OrdinalIgnoreCase);
        var stubs = named.Where(f => f.IsThunk && named.Exists(target => CanLeadTo(f, target))).ToList();
        return (named.Except(stubs).ToList(), stubs);

        List<NativeFunction> Named(StringComparison comparison) =>
            binary.Functions.Where(f => f.Name.Equals(nameOrAddress, comparison) || nameOrAddress.Equals(f.FullName, comparison)).ToList();
    }

    /// <summary>
    /// What a stub jumps to is not stored, but it has the full name and the signature of that function. Without both
    /// signatures it stays open which of several overloads that is.
    /// </summary>
    private static bool CanLeadTo(NativeFunction stub, NativeFunction target) =>
        stub.IsThunk && !target.IsThunk && stub.Name == target.Name && stub.FullName == target.FullName
        && (stub.Signature == target.Signature || stub.Signature is null || target.Signature is null);

    /// <summary>The stubs of this function, and those that can also be of another one, whose callers say nothing about this one.</summary>
    private static (List<NativeFunction> Sure, List<NativeFunction> Unsure) StubsOf(NativeFunction function, NativeBinaryInfo binary)
    {
        var candidates = binary.Functions.Where(f => CanLeadTo(f, function)).ToLookup(stub =>
            stub.Signature == function.Signature && binary.Functions.Count(target => CanLeadTo(stub, target)) == 1);
        return ([.. candidates[true]], [.. candidates[false]]);
    }

    /// <summary>Engines write addresses with or without zeros in front.</summary>
    private static bool HasAddress(NativeFunction function, string address) =>
        function.EntryAddress.Equals(address, StringComparison.OrdinalIgnoreCase)
        || (address.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && ZwordSweepParser.TryParseAddress(address, out var wanted)
            && ZwordSweepParser.TryParseAddress(function.EntryAddress, out var entry) && wanted == entry);

    /// <summary>Overloads, lambdas and methods of different classes can share a name; only the address sets them apart.</summary>
    private static string RenderList(NativeBinaryInfo binary, string name, List<NativeFunction> functions, List<NativeFunction> stubs, Func<string, string, string>? hide)
    {
        hide ??= (_, text) => text;
        var file = hide("name", Path.GetFileName(binary.Path));
        var sb = new StringBuilder();
        Line($"{functions.Count} functions in {file} are named '{name}':");
        string Shown(string text) => Cut(hide("name", text));
        foreach (var function in functions.Take(MaxListed))
        {
            var source = function.SourceFile is null ? string.Empty : $"  ({Shown(function.SourceFile)})";
            // The signature has the short name, so it cannot stand for the full one.
            Line($"  {function.EntryAddress}  {Shown(function.FullName ?? function.Name)}{(function.Signature is null ? string.Empty : $"  {Shown(function.Signature)}")}{source}{(function.IsThunk ? "  (stub)" : string.Empty)}");
        }
        if (functions.Count > MaxListed)
            Line($"  and {functions.Count - MaxListed} more");
        if (stubs.Count > 0)
            Line(DescribeStubs(stubs));
        Line($"To read one, pass its address: --name {functions[0].EntryAddress}{BinaryArgument(Path.GetFileName(binary.Path), file)}");
        return sb.ToString();

        void Line(string text) => sb.AppendLine(TerminalText.Escape(text));
    }

    private const int MaxListed = 50;
    private const int MaxStubs = 5;
    private const int MaxNameInList = 160;

    /// <summary>Characters that a shell reads inside double quotes, or that end them.</summary>
    private static readonly SearchValues<char> NotInQuotes = SearchValues.Create("\"'$`%!\\");

    /// <summary>
    /// The user copies this into a shell, and the file name is from an unknown program. Empty when no quoting makes the
    /// name safe in every shell, or when it is not shown as it is.
    /// </summary>
    private static string BinaryArgument(string file, string shown)
    {
        if (file != shown || TerminalText.Escape(file) != file || file.StartsWith('-') || file.AsSpan().ContainsAny(NotInQuotes))
            return string.Empty;
        return file.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ? $" --binary {file}" : $" --binary \"{file}\"";
    }

    /// <summary>Names of C++ templates can have thousands of characters.</summary>
    private static string Cut(string text)
    {
        if (text.Length <= MaxNameInList)
            return text;
        return text[..(char.IsHighSurrogate(text[MaxNameInList - 1]) ? MaxNameInList - 1 : MaxNameInList)] + "...";
    }

    private static string DescribeStubs(List<NativeFunction> stubs) => "Stubs of this name, which only jump to another function: " + Addresses(stubs);

    private static string Addresses(List<NativeFunction> stubs) =>
        $"{string.Join(", ", stubs.Take(MaxStubs).Select(f => f.EntryAddress))}{(stubs.Count > MaxStubs ? $" and {stubs.Count - MaxStubs} more" : string.Empty)}";

    /// <summary><c>sub_1800030e0</c> is a label made from the address, not a symbol zword can look up.</summary>
    private static string ToAddress(string name) =>
        name.StartsWith("sub_", StringComparison.OrdinalIgnoreCase) && ZwordSweepParser.TryParseAddress("0x" + name[4..], out var address)
            ? ZwordSweepParser.FormatAddress(address) : name;

    private static string DescribeMiss(NativeBinaryInfo binary, string name, bool fromZword, bool zwordAnswered)
    {
        var file = Path.GetFileName(binary.Path);
        var stored = binary.Functions.Count;
        var madeUp = binary.Functions.Count(f => f.IsGeneratedName);
        var hint = madeUp == 0 || name.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? string.Empty
            : $" {madeUp} of {stored} stored functions {(madeUp == 1 ? "has a name" : "have names")} made up by the engine, so it can still be there. Look for a text that it uses with `prybar native search`.";
        if (zwordAnswered)
            return $"{file}: no function named '{name}' (zword knows no such name or address).{hint}";
        if (stored == 0)
            return $"{file}: '{name}' not found, because no functions are stored for this binary{(fromZword ? " and zword could not be asked" : string.Empty)}.";

        var truncated = binary.FunctionTotal > stored;
        var count = truncated ? $"{stored} of {binary.FunctionTotal}" : $"{stored}";
        if (fromZword)
            return $"{file}: '{name}' is not in the stored list ({count} functions stored), and zword could not be asked, so it may still exist.";
        return truncated
            ? $"{file}: '{name}' is not in the stored list ({count} functions stored). Re-run `prybar native analyze` with a higher --max-functions."
            : $"{file}: no function named '{name}' ({count} functions stored).{hint}";
    }

    /// <summary><c>Answered</c> is true when zword replied, also when the reply was that it knows no such function.</summary>
    private async Task<(ZwordFunctionAnswer? Answer, bool Answered)> AskAsync(NativeBinaryInfo binary, string nameOrAddress, bool reportUnknownFunction, CancellationToken ct)
    {
        if (!_clients.TryGetValue(binary.Path, out var client))
        {
            client = await OpenAsync(binary, ct).ConfigureAwait(false);
            _clients[binary.Path] = client;
        }
        if (client is null)
            return (null, false);

        var (answer, error) = await client.DescribeFunctionAsync(binary.Sha256, nameOrAddress, ct).ConfigureAwait(false);
        // "Not in this binary" is the normal case when several binaries are searched.
        if (error is not null && (reportUnknownFunction || error != ZwordClient.FunctionNotFound))
            _notes.Add($"{Path.GetFileName(binary.Path)}: {error}");
        return (answer, answer is not null || error == ZwordClient.FunctionNotFound);
    }

    private async Task<ZwordClient?> OpenAsync(NativeBinaryInfo binary, CancellationToken ct)
    {
        var fileName = Path.GetFileName(binary.Path);
        var path = Path.Combine(projectDirectory, binary.Path);
        if (zword is null)
        {
            _notes.Add($"{fileName}: showing stored data only. {zwordMissing}");
            return null;
        }
        if (!File.Exists(path))
        {
            _notes.Add($"{fileName}: showing stored data only, because {binary.Path} no longer exists.");
            return null;
        }

        var workDirectory = Path.Combine(projectDirectory, "native", "work");
        var (version, error) = await new ZwordClient(zword, workDirectory, timeout).GetVersionAsync(ct).ConfigureAwait(false);
        if (version is not null)
        {
            if (ZwordClient.UntestedVersionNote(version) is { } note)
                _notes.Add(note);
            var client = new ZwordClient(zword, NativeBinaryAnalyzer.ZwordStorePath(workDirectory, version), timeout);
            (var id, error) = await client.ImportAsync(path, ct).ConfigureAwait(false);
            if (id == binary.Sha256)
                return client;
            error ??= $"{binary.Path} changed since it was analyzed; run `prybar native analyze` again";
        }
        _notes.Add($"{fileName}: showing stored data only. {error}");
        return null;
    }

    /// <summary>Calls the pseudocode shows and zword's list does not have, for example through a pointer zword resolved.</summary>
    private static List<string> CallsOnlyInPseudocode(NativeBinaryInfo binary, string functionName, ZwordFunctionAnswer? answer)
    {
        if (answer?.Pseudocode is null)
            return [];
        var listed = (answer.Callees ?? []).Append(functionName.Split(' ')[0]).Select(Plain).ToHashSet(StringComparer.Ordinal);
        return ZwordSweepParser.ExtractCalls(answer.Pseudocode).Where(call => !IsListed(call) && !IsNotation(call)).ToList();

        // C++ names are listed in their mangled form, which contains the plain name.
        bool IsListed(string call) => listed.Contains(Plain(call))
            || (call.Contains("::", StringComparison.Ordinal) && listed.Any(l => l.Contains(call[(call.LastIndexOf(':') + 1)..], StringComparison.Ordinal)));

        // Names like __rotate_left16 and zw_divsd stand for an instruction, unless the binary has a symbol of that name.
        bool IsNotation(string call) => (call.StartsWith("__", StringComparison.Ordinal) || call.StartsWith("zw_", StringComparison.Ordinal))
            && !binary.Imports.Concat(binary.Exports).Any(s => Plain(s.Name) == Plain(call))
            && !binary.Functions.Any(f => Plain(f.Name) == Plain(call));
    }

    /// <summary>A name without library, version suffix and leading underscores, which the list and the pseudocode write differently.</summary>
    private static string Plain(string label)
    {
        var name = label[(label.LastIndexOf('!') + 1)..];
        var at = name.IndexOf('@', 1 <= name.Length ? 1 : 0);
        return (at > 0 ? name[..at] : name).TrimStart('_');
    }

    internal static string Render(NativeBinaryInfo binary, NativeFunction? stored, ZwordFunctionAnswer? answer, Func<string, string, string>? hide = null)
    {
        var isHiding = hide is not null;
        hide ??= (_, text) => text;
        var engine = NativeCommand.EngineLabel(NativeBinaryAnalyzer.FunctionEngine(binary));
        // Zword's stored entries never hold callers or callees, so an empty list there means "not asked".
        var callsStored = stored is not null && engine != "zword";
        var name = stored is not null && answer?.Name.Contains(" (part of ", StringComparison.Ordinal) != true ? stored.Name : answer?.Name ?? stored!.Name;

        var sb = new StringBuilder();
        var details = new List<string> { hide("name", Path.GetFileName(binary.Path)) };
        if (stored?.Size > 0)
            details.Add($"{stored.Size} bytes");
        if (stored?.IsThunk == true)
            details.Add("thunk");
        if (stored?.IsExternal == true)
            details.Add("external");
        if (stored?.IsGeneratedName == true)
            details.Add("name made up by the engine");
        Line($"## {hide("name", name)} @ {stored?.EntryAddress ?? answer!.Address}  ({string.Join(", ", details)})");
        if (stored?.FullName is { } fullName)
            Line($"Full name: {hide("name", fullName)}");
        if (stored?.Signature is { } signature)
            Line($"Signature: {hide("name", signature)}");
        if (stored?.SourceFile is { } sourceFile)
            Line($"Source file: {hide("name", sourceFile)}");
        if (stored is not null && OriginCounts.AreKnown(binary.Functions))
        {
            Line("Origin: " + stored.Origin switch
            {
                CodeOrigin.Own => "own code (its source file is not one of the compiler or an SDK; it can be of another library that was built in)",
                CodeOrigin.Library => "library code (of the compiler or an SDK, so probably not what the program is about)",
                _ => "unknown (nothing shows whether it is the program's own code or library code)",
            });
        }
        var (stubs, unsureStubs) = stored is null ? ([], []) : StubsOf(stored, binary);
        if (stubs.Count > 0)
            Line(DescribeStubs(stubs));
        if (unsureStubs.Count > 0)
            Line("Stubs that can also belong to another function of this name, so their callers are not listed here: " + Addresses(unsureStubs));
        var throughStubs = stubs.SelectMany(s => s.Callers).Distinct(StringComparer.Ordinal).ToList();
        // Ghidra says nothing about calls it could not resolve; for zword the pseudocode shows whether there are any.
        var unresolved = callsStored || answer?.Pseudocode is null ? "; indirect calls are not followed"
            : ZwordSweepParser.HasIndirectCalls(answer.Pseudocode) ? "; the pseudocode has indirect calls, whose targets are not known" : string.Empty;
        var unlisted = callsStored ? [] : CallsOnlyInPseudocode(binary, name, answer);
        AppendCalls("Callers", callsStored ? stored!.Callers : answer?.Callers, "; calls through pointers and tables are not covered");
        if (throughStubs.Count > 0)
            AppendCalls("Callers of these stubs", throughStubs, string.Empty);
        AppendCalls("Callees", callsStored ? stored!.Callees : answer?.Callees is null && unlisted.Count == 0 ? null : [.. answer?.Callees ?? [], .. unlisted.Select(c => c + " (from the pseudocode)")], unresolved);

        var pseudocode = answer?.Pseudocode ?? stored?.Pseudocode;
        var strings = stored?.ReferencedStrings ?? ZwordSweepParser.ExtractStrings(answer?.Pseudocode ?? string.Empty);
        if (isHiding)
            strings = TrafficRedactor.RedactNamed(strings, pseudocode);
        if (strings.Count > 0)
        {
            Line("Strings:");
            foreach (var s in strings)
                Line($"  \"{CStringEscapes.Encode(hide("string", s))}\"");
        }
        var jni = binary.JniBindings.FirstOrDefault(j => j.Symbol.Equals(name, StringComparison.Ordinal));
        if (jni is not null)
            Line($"JNI: {hide("name", $"{jni.JavaClass}.{jni.JavaMethod}{(jni.Signature is null ? string.Empty : $" ({jni.Signature})")}")}");
        Line(string.Empty);

        // A stored copy is capped, so the text zword just returned is preferred when there is one.
        sb.AppendLine(TerminalText.Escape(pseudocode is null ? null : hide("code", pseudocode), keepLines: true) is { Length: > 0 } code ? code
            : stored?.IsThunk == true ? "(no pseudocode: this is a stub, which only jumps to another function)" : "(no pseudocode — re-run `prybar native analyze --decompile`)");
        Line(string.Empty);

        var status = answer?.Pseudocode is not null ? answer.PseudocodeStatus : stored?.Status;
        if (pseudocode is not null && status is not null and not "complete")
            Line($"Warning: decompilation status is {status}; the pseudocode does not cover everything the function does.");
        if (unlisted.Count > 0)
            Line($"Limitation: zword's list of callees lacks {unlisted.Count} that its pseudocode shows; they are marked above.");
        foreach (var problem in answer?.Problems ?? [])
            Line($"Limitation: {hide("note", problem)}");

        var engines = new List<string>();
        if (stored is not null)
            engines.Add($"{engine} (stored)");
        if (answer is not null)
            engines.Add("zword (asked now)");
        Line($"Evidence: static decompilation by {string.Join(" and ", engines)}; resolved calls only, no runtime confirmation.");
        return sb.ToString();

        void Line(string text) => sb.AppendLine(TerminalText.Escape(text));

        void AppendCalls(string label, IReadOnlyList<string>? calls, string whenNone) => Line(calls is null
            ? $"{label}: not known (zword was not able to answer)"
            : $"{label} ({calls.Count}): {(calls.Count == 0 ? "none found" + whenNone : string.Join(", ", calls.Select(c => hide("name", c))))}");
    }
}
