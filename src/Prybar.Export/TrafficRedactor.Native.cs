using System.Text.Json;
using System.Text.Json.Nodes;
using Prybar.Core.Models;
using Prybar.Core.Utilities;
using Prybar.Export.Generators;
using Prybar.Native;

namespace Prybar.Export;

public sealed partial class TrafficRedactor
{
    /// <summary>
    /// Removes stored and learned secrets from findings about native code, before a generator shortens a text and leaves
    /// half of one. The generators hide what looks like a credential themselves.
    /// </summary>
    public NativeKnowledge Redact(NativeKnowledge knowledge)
    {
        ArgumentNullException.ThrowIfNull(knowledge);
        return WithoutKnown(knowledge) with
        {
            Binaries = [.. knowledge.Binaries.Select(b => WithoutKnown(b) with { Functions = [.. b.Functions.Select(WithoutKnown)] })],
        };
    }

    /// <summary>The overview for a page. The binaries in it keep their functions as they are.</summary>
    internal NativeKnowledge RedactOverview(NativeKnowledge knowledge)
    {
        var known = WithoutKnown(knowledge) with { Binaries = [.. knowledge.Binaries.Select(WithoutKnown)] };
        return known with { OpenUnknowns = [.. known.OpenUnknowns.Select(RedactForms)] };
    }

    /// <summary>One binary for a page. Its functions stay as they are.</summary>
    internal NativeBinaryInfo RedactDetails(NativeBinaryInfo binary)
    {
        var known = WithoutKnown(binary);
        return known with
        {
            Urls = [.. known.Urls.Select(u => u with { Url = SecretRedactor.Redact(RedactUrl(u.Url)) })],
            Limitations = [.. known.Limitations.Select(SecretRedactor.Redact)],
            Package = known.Package is null ? null : Change(known.Package, SecretRedactor.Redact),
            Assemblies = [.. known.Assemblies.Select(a => Change(a, SecretRedactor.Redact))],
        };
    }

    /// <summary>One function for a page, by the same rules as in the report.</summary>
    internal NativeFunction RedactDetails(NativeFunction function)
    {
        var known = WithoutKnown(function);
        return known with
        {
            Pseudocode = known.Pseudocode is null ? null : SecretRedactor.RedactCode(known.Pseudocode),
            ReferencedStrings = [.. known.ReferencedStrings.Select(SecretRedactor.Redact)],
        };
    }

    /// <summary>What <c>prybar native search</c> prints and a specification quotes, by the same rules as in the report. Hidden lines of code and settings stay as lines.</summary>
    /// <param name="kind">"url", "string", "source" for C#, "code" for pseudocode, "settings" for the settings file of a program, "note" for a sentence, or anything else for a name.</param>
    /// <param name="text">The whole text: half a credential would not be recognized.</param>
    public string RedactFound(string kind, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return kind switch
        {
            "url" => SecretRedactor.Redact(RedactUrl(text)),
            "string" or "note" => SecretRedactor.Redact(ReplaceKnown(text)),
            "source" => RedactCode(text, isCSharp: true),
            "code" => RedactCode(text, isCSharp: false),
            "settings" => _forSettings.Value.RedactSettings(text),
            _ => RedactName(text),
        };
    }

    /// <summary>The path of a binary as pages show it.</summary>
    internal string RedactBinaryPath(string path) => RedactName(path);

    private static ResidualUnknown RedactForms(ResidualUnknown unknown) => unknown with
    {
        Question = SecretRedactor.Redact(unknown.Question),
        Context = unknown.Context is null ? null : SecretRedactor.Redact(unknown.Context),
        SuggestedAction = unknown.SuggestedAction is null ? null : SecretRedactor.Redact(unknown.SuggestedAction),
    };

    private NativeKnowledge WithoutKnown(NativeKnowledge knowledge) => knowledge with
    {
        Inventory = knowledge.Inventory is not { } app ? null : app with
        {
            Folder = RedactName(app.Folder),
            MainSelection = ReplaceKnown(app.MainSelection),
            UnpackedElectronApp = Known(app.UnpackedElectronApp),
            Files = [.. app.Files.Select(f => f with
            {
                Path = RedactName(f.Path),
                Role = Known(f.Role),
                StatedAs = Known(f.StatedAs),
                AnalyzedAs = f.AnalyzedAs is null ? null : RedactName(f.AnalyzedAs),
                NotAnalyzedReason = Known(f.NotAnalyzedReason),
                AnalyzedBy = Known(f.AnalyzedBy),
            })],
        },
        OpenUnknowns = [.. knowledge.OpenUnknowns.Select(WithoutKnown)],
        NotReached = [.. knowledge.NotReached.Select(RedactName)],
        Problems = Known(knowledge.Problems),
    };

    private NativeBinaryInfo WithoutKnown(NativeBinaryInfo binary) => binary with
    {
        Path = RedactName(binary.Path),
        SourcePath = binary.SourcePath is null ? null : RedactName(binary.SourcePath),
        NeededLibraries = [.. binary.NeededLibraries.Select(RedactName)],
        Imports = [.. binary.Imports.Select(WithoutKnown)],
        Exports = [.. binary.Exports.Select(WithoutKnown)],
        JniBindings = [.. binary.JniBindings.Select(j => j with { Symbol = RedactName(j.Symbol), JavaClass = RedactName(j.JavaClass), JavaMethod = RedactName(j.JavaMethod) })],
        Types = [.. binary.Types.Select(t => t with { Name = RedactName(t.Name) })],
        SourceFolder = binary.SourceFolder is null ? null : RedactName(binary.SourceFolder),
        Urls = [.. binary.Urls.Select(u => u with { Url = RemoveKnownFromUrl(u.Url), Context = Known(u.Context), SourceFile = u.SourceFile is null ? null : RedactName(u.SourceFile) })],
        Libraries = [.. binary.Libraries.Select(l => l with { MatchedIndicators = Known(l.MatchedIndicators) })],
        Evidence = [.. binary.Evidence.Select(e => e with { Location = Known(e.Location), Limitations = Known(e.Limitations) })],
        Unknowns = [.. binary.Unknowns.Select(WithoutKnown)],
        Limitations = Known(binary.Limitations),
        UnreadLibraries = [.. binary.UnreadLibraries.Select(RedactName)],
        Package = binary.Package is null ? null : Change(binary.Package, t => ReplaceKnown(t)),
        Assemblies = [.. binary.Assemblies.Select(a => Change(a, RedactName))],
        DebugFile = binary.DebugFile is null ? null : binary.DebugFile with { Name = RedactName(binary.DebugFile.Name) },
    };

    private static DotNetAssembly Change(DotNetAssembly assembly, Func<string, string> change) => assembly with
    {
        Name = change(assembly.Name),
        TargetFramework = assembly.TargetFramework is null ? null : change(assembly.TargetFramework),
        RuntimeVersion = assembly.RuntimeVersion is null ? null : change(assembly.RuntimeVersion),
        References = [.. assembly.References.Select(r => r with { Name = change(r.Name) })],
    };

    private static PackageManifest Change(PackageManifest package, Func<string, string> change) => package with
    {
        Name = package.Name is null ? null : change(package.Name),
        Version = package.Version is null ? null : change(package.Version),
        Description = package.Description is null ? null : change(package.Description),
        Main = package.Main is null ? null : change(package.Main),
        Dependencies = [.. package.Dependencies.Select(d => new PackageDependency(change(d.Name), change(d.Version)))],
    };

    /// <summary>Hides the texts of a function that its pseudocode gives to the name of a secret.</summary>
    /// <param name="strings">The texts.</param>
    /// <param name="pseudocode">The pseudocode, if there is any.</param>
    public static IReadOnlyList<string> RedactNamed(IReadOnlyList<string> strings, string? pseudocode)
    {
        ArgumentNullException.ThrowIfNull(strings);
        if (strings.Count == 0 || pseudocode is null)
            return strings;
        var named = SecretRedactor.NamedSecrets(pseudocode);
        return named.Count == 0 ? strings : [.. strings.Select(s => named.Contains(s) ? Mark : s)];
    }

    /// <summary>The same for the stored file, which pages show as it is.</summary>
    private static string RedactNamed(string binariesFile)
    {
        try
        {
            var changed = false;
            var root = JsonNode.Parse(binariesFile);
            foreach (var function in Items(root, "binaries").SelectMany(b => Items(b, "functions")))
            {
                if (function?["pseudocode"] is not System.Text.Json.Nodes.JsonValue code || !code.TryGetValue<string>(out var text) || function["referencedStrings"] is not JsonArray strings)
                    continue;
                var named = SecretRedactor.NamedSecrets(text);
                for (var i = 0; named.Count > 0 && i < strings.Count; i++)
                {
                    if (strings[i] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var s) && named.Contains(s))
                        (strings[i], changed) = (Mark, true);
                }
            }
            return changed ? root!.ToJsonString(Indented) : binariesFile;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return binariesFile; // Damaged. It is still searched as text.
        }

        static IEnumerable<JsonNode?> Items(JsonNode? node, string name) => (node as JsonObject)?[name] as JsonArray ?? [];
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private NativeFunction WithoutKnown(NativeFunction function) => function with
    {
        Name = RedactName(function.Name),
        Callers = [.. function.Callers.Select(RedactName)],
        Callees = [.. function.Callees.Select(RedactName)],
        ReferencedStrings = Known(RedactNamed(function.ReferencedStrings, function.Pseudocode)),
        Pseudocode = Known(function.Pseudocode),
        FullName = function.FullName is null ? null : RedactName(function.FullName),
        Signature = function.Signature is null ? null : RedactName(function.Signature),
        SourceFile = function.SourceFile is null ? null : RedactName(function.SourceFile),
    };

    private NativeSymbol WithoutKnown(NativeSymbol symbol) => symbol with
    {
        Name = RedactName(symbol.Name),
        Library = symbol.Library is null ? null : RedactName(symbol.Library),
        ForwardsTo = symbol.ForwardsTo is null ? null : RedactName(symbol.ForwardsTo),
        DeclaredBy = symbol.DeclaredBy is null ? null : RedactName(symbol.DeclaredBy),
    };

    private ResidualUnknown WithoutKnown(ResidualUnknown unknown) => unknown with
    {
        Question = ReplaceKnown(unknown.Question),
        Context = Known(unknown.Context),
        SuggestedAction = Known(unknown.SuggestedAction),
    };

    private string RemoveKnownFromUrl(string url)
    {
        var redacted = ReplaceKnown(url, UrlMark);
        if (redacted.IndexOf("://", StringComparison.Ordinal) is not (>= 0 and var scheme))
            return redacted;
        var server = ServerAddress.FindUserEnd(redacted, scheme + 3) is var userEnd and >= 0 ? userEnd + 1 : scheme + 3;
        var end = redacted.AsSpan(server).IndexOfAny("/?#;") is var at and >= 0 ? server + at : redacted.Length;
        return redacted[..server] + RedactServer(redacted[server..end]) + redacted[end..];
    }

    private string? Known(string? text) => text is null ? null : ReplaceKnown(text);

    private List<string> Known(IReadOnlyList<string> texts) => [.. texts.Select(t => ReplaceKnown(t))];
}
