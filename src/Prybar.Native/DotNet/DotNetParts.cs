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

    /// <param name="name">Name of an assembly, without extension.</param>
    /// <param name="token">Its public key token; empty when it has none.</param>
    public static bool IsPart(string name, string token) => Tokens.Contains(token) && HasUsualName(name + ".dll");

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
            return identity.Culture.Length > 0 || (Tokens.Contains(identity.Token) && HasUsualName(file));
        // Native code has no token. The helpers of .NET have names like System.IO.Compression.Native.dll.
        return StartsWith(file, NativeNames) || (DotNetAnalyzer.IsFrameworkName(file) && file.Contains(".Native.", StringComparison.OrdinalIgnoreCase));
    }

    private static bool StartsWith(string file, string[] names) => names.Any(n => file.StartsWith(n, StringComparison.OrdinalIgnoreCase));
}
