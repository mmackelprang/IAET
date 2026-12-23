using Prybar.Core.Models;
using Prybar.Native.DotNet;
using Prybar.Native.Electron;

namespace Prybar.Native;

/// <summary>Gives each file of an application to the analyzer for its kind.</summary>
public static class AppFileAnalyzer
{
    /// <param name="copy">The copy in the project.</param>
    /// <param name="projectRelativePath">Its path in the project.</param>
    /// <param name="file">What the inventory says about the file.</param>
    /// <param name="native">Options for machine code.</param>
    /// <param name="dotNet">Options for .NET code.</param>
    /// <param name="ct">Cancels the analysis.</param>
    public static async Task<NativeBinaryInfo> AnalyzeAsync(string copy, string projectRelativePath, AppFile file, NativeAnalysisOptions native, DotNetOptions dotNet, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        switch (file.Kind)
        {
            case AppFileKind.DotNet:
                return await DotNetAnalyzer.AnalyzeAsync(copy, projectRelativePath, dotNet, ct).ConfigureAwait(false);
            case AppFileKind.ElectronArchive or AppFileKind.ElectronFolder:
                return await ElectronAnalyzer.AnalyzeAsync(copy, projectRelativePath, file.Kind, ct).ConfigureAwait(false);
            default:
                var info = await NativeBinaryAnalyzer.AnalyzeAsync(copy, projectRelativePath, null, native, ct).ConfigureAwait(false);
                return file.IsDotNetBundle ? await DotNetAnalyzer.AddBundleAsync(copy, info, dotNet, ct).ConfigureAwait(false) : info;
        }
    }

    /// <summary>The tools that a person would name for this result, such as "zword" or "dotnet-metadata, ilspycmd".</summary>
    public static string AnalyzerOf(NativeBinaryInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        IEnumerable<string> own = info.Providers.Where(p => p is DotNetAnalyzer.MetadataProvider or DotNetAnalyzer.IlspyProvider or ElectronAnalyzer.ArchiveProvider or ElectronAnalyzer.ScriptProvider or "zword" or "ghidra");
        if (info.Kind == AppFileKind.Native)
            own = own.Prepend("static analysis");
        return string.Join(", ", own.Distinct(StringComparer.Ordinal));
    }
}
