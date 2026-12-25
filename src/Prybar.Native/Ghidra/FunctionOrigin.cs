using Prybar.Core.Models;

namespace Prybar.Native.Ghidra;

/// <summary>
/// Tells a program's own functions from library code. <c>PrybarGhidraExport.java</c> has the same rule, because it
/// writes library code last, where the limit cuts it first.
/// </summary>
internal static class FunctionOrigin
{
    /// <summary>Folders of the compiler, its runtime and the SDKs, in lower case.</summary>
    internal static readonly string[] LibraryFolders =
    [
        "/vc/include/", "/vc/tools/msvc/", "/crt_bld/", "/crt/src/", "/vctools/",
        "/windows kits/", "/microsoft sdks/", "/public/sdk/", "/atlmfc/", "/ucrt/",
    ];

    /// <summary>What the full name of a function of the C++ library or of the runtime checks starts with.</summary>
    internal static readonly string[] LibraryNames = ["std::", "_RTC_"];

    /// <param name="sourcePath">Where the source file was when the program was built, if a debug file says so.</param>
    /// <param name="knownLibraryFunction">Whether Ghidra recognized the code of a library function.</param>
    /// <param name="fullName">The name with its namespace or class.</param>
    public static CodeOrigin Of(string? sourcePath, bool knownLibraryFunction, string fullName)
    {
        if (!string.IsNullOrEmpty(sourcePath))
        {
            var path = sourcePath.Replace('\\', '/');
            return LibraryFolders.Any(f => path.Contains(f, StringComparison.OrdinalIgnoreCase)) ? CodeOrigin.Library : CodeOrigin.Own;
        }
        return knownLibraryFunction || LibraryNames.Any(n => fullName.StartsWith(n, StringComparison.Ordinal)) ? CodeOrigin.Library : CodeOrigin.Unknown;
    }
}
