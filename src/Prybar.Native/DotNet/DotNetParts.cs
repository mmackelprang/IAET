using Prybar.Core.Models;

namespace Prybar.Native.DotNet;

/// <summary>
/// Tells the parts of .NET from libraries of an application. A name alone does not decide: anyone can name a library
/// <c>System.Shop</c>. The public key token is not checked against a signature, so this is no proof of origin either.
/// </summary>
internal static class DotNetParts
{
    /// <summary>The tokens that Microsoft uses for the .NET Framework, .NET, ASP.NET Core and their packages.</summary>
    private static readonly HashSet<string> Tokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "b77a5c561934e089", "b03f5f7f11d50a3a", "31bf3856ad364e35", "cc7b13ffcd2ddd51", "7cec85d7bea7798e", "adb9793829ddae60",
    };

    /// <summary>Managed parts whose names start in no common way.</summary>
    private static readonly string[] ManagedNames = ["Accessibility.", "DirectWriteForwarder.", "ReachFramework.", "WindowsFormsIntegration."];

    /// <summary>Parts of the .NET runtime that are not .NET code themselves.</summary>
    private static readonly string[] NativeNames =
        ["coreclr", "clrjit", "clrgc", "clretwrc", "mscordaccore", "mscordbi", "mscorrc", "hostpolicy", "hostfxr", "msquic", "ucrtbase", "api-ms-win-", "vcruntime", "D3DCompiler_47_cor3", "PenImc_cor3", "PresentationNative_cor3", "wpfgfx_cor3"];

    /// <summary>
    /// Says where a referenced assembly is from. Packages of Microsoft have the same public keys as .NET itself, and some
    /// libraries are both a part of a framework and a package, so this can stay open.
    /// </summary>
    /// <param name="name">Name of the assembly, without extension.</param>
    /// <param name="version">The version that the file was built against.</param>
    /// <param name="token">Its public key token; empty when it has none.</param>
    /// <param name="target">The target framework of the file that refers to it, as in its metadata; null when it does not say.</param>
    public static AssemblyReferenceInfo Describe(string name, Version version, string token, string? target)
    {
        var isMicrosoft = Tokens.Contains(token) && HasUsualName(name + ".dll") && !name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.OrdinalIgnoreCase);
        var isPart = isMicrosoft && (name is "mscorlib" or "netstandard" || (target ?? ".NETFramework") switch
        {
            // Packages for it have versions such as 4.2.0.0, and the framework's own have 4.0.0.0.
            var t when t.StartsWith(".NETFramework", StringComparison.Ordinal) => DotNetNames.Framework.Contains(name) && (version.Major != 4 || version is { Minor: 0, Build: 0 }),
            var t when t.StartsWith(".NETCoreApp", StringComparison.Ordinal) => (DotNetNames.Core.Contains(name) || DotNetNames.Desktop.Contains(name)) && !IsNewer(version, t),
            _ => false,
        });
        return new AssemblyReferenceInfo(name, version.ToString(), isPart, isMicrosoft && !isPart);
    }

    /// <summary>A library with a higher version than the target framework came as a package. Up to .NET Core 3.1 the numbers were not related.</summary>
    private static bool IsNewer(Version version, string target) =>
        version.Major >= 5 && target.IndexOf("Version=v", StringComparison.Ordinal) is > 0 and var at
        && int.TryParse(target.AsSpan(at + 9).Contains('.') ? target.AsSpan(at + 9, target.AsSpan(at + 9).IndexOf('.')) : target.AsSpan(at + 9), out var major)
        && version.Major > major && version.Major < 100;

    private static bool HasUsualName(string file) => DotNetAnalyzer.IsFrameworkName(file) || StartsWith(file, ManagedNames);

    /// <summary>True for a part of .NET and for a translation, which say little about the application.</summary>
    /// <param name="path">A library that was packed into a program.</param>
    /// <param name="type">What the list of dependencies calls it, such as "runtimepack"; null when it does not name it.</param>
    public static bool IsPartOrTranslation(string path, string? type)
    {
        if (type == "runtimepack")
            return true;
        var file = Path.GetFileName(path);
        if (AssemblyFacts.IdentityOf(path) is { } identity)
            return identity.Culture.Length > 0 || (Tokens.Contains(identity.Token) && IsKnownPart(Path.GetFileNameWithoutExtension(file)));
        // Native code has no token. The helpers of .NET have names like System.IO.Compression.Native.dll.
        return StartsWith(file, NativeNames) || (DotNetAnalyzer.IsFrameworkName(file) && file.Contains(".Native.", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsKnownPart(string name) => DotNetNames.Core.Contains(name) || DotNetNames.Desktop.Contains(name) || DotNetNames.Framework.Contains(name);

    private static bool StartsWith(string file, string[] names) => names.Any(n => file.StartsWith(n, StringComparison.OrdinalIgnoreCase));
}
