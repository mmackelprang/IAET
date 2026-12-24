namespace Prybar.Specification.Facts;

/// <summary>
/// What Microsoft's documentation said on 2026-12-23 about parts of .NET Framework that current .NET does not have, and
/// about versions that are out of support. A technology that has a NuGet package from Microsoft, or that works on
/// Windows only, is not in the list: Windows Forms, WPF, services, the client of WCF, <c>System.Configuration</c>.
/// </summary>
internal static class PlatformNotes
{
    internal const string SourceLimit = "This is from Microsoft's documentation of 2026-12-23, not from the file.";
    internal const string InPlaceLimit = "A program for this version also runs on later versions of .NET Framework 4, which have their own dates.";
    internal const string Ltsc2015Limit = "On Windows 10 Enterprise LTSC 2015 it ended in October 2025.";

    private const string Workflow = "Windows Workflow Foundation is not part of current .NET.";

    // Unavailable: https://learn.microsoft.com/dotnet/core/porting/net-framework-tech-unavailable
    // Server:      https://learn.microsoft.com/dotnet/standard/choosing-core-framework-server
    // API:         https://learn.microsoft.com/dotnet/api/<name>?view=net-10.0, which shows .NET Framework instead when .NET 10 does not have it
    // Adapters:    https://learn.microsoft.com/aspnet/core/migration/fx-to-core/inc/systemweb-adapters
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["System.Runtime.Remoting"] = ".NET Remoting is not part of current .NET.", // Unavailable
        ["System.EnterpriseServices"] = "System.EnterpriseServices (COM+) is not part of current .NET.", // Unavailable
        ["System.Workflow.Activities"] = Workflow, // Unavailable
        ["System.Workflow.ComponentModel"] = Workflow,
        ["System.Workflow.Runtime"] = Workflow,
        ["System.Activities"] = Workflow,
        ["System.WorkflowServices"] = "Workflow Services (WCF with Windows Workflow Foundation) are not part of current .NET.", // Server
        ["System.Data.Services"] = "WCF Data Services are not part of current .NET.", // Server
        ["System.Web"] = "ASP.NET Web Forms is not part of current .NET. Of the namespace System.Web, current .NET itself contains the class HttpUtility, and Microsoft's package Microsoft.AspNetCore.SystemWebAdapters has HttpContext and other types.", // Server, API: system.web, and Adapters
        ["System.Web.Services"] = "ASP.NET web services (ASMX) and the classes for their clients in System.Web.Services are not part of current .NET.", // API: system.web.services.webservice, system.web.services.protocols.soapprotocolversion
        ["System.Web.Extensions"] = "System.Web.Extensions (ASP.NET AJAX, JavaScriptSerializer) is not part of current .NET.", // API: system.web.script.serialization.javascripttyperesolver
        ["System.Data.Linq"] = "LINQ to SQL is not part of current .NET.", // API: system.data.linq
        ["System.Data.OracleClient"] = "The Oracle provider of .NET Framework (System.Data.OracleClient) is not part of current .NET.", // API: system.data.oracleclient.oraclebfile
        ["System.Messaging"] = "System.Messaging (Message Queuing, MSMQ) is not part of current .NET.", // API: system.messaging.messagequeueexception
    };

    // Only versions whose support had ended when the list was made. .NET Framework 2.0 and 3.0 are left out, because
    // they stay supported as parts of 3.5 SP1, and so are 3.5 SP1 and 4.6.2 and later, which are supported.
    // https://learn.microsoft.com/lifecycle/faq/dotnet-framework
    // https://learn.microsoft.com/lifecycle/products/microsoft-net-and-net-core
    private static readonly Dictionary<string, (string Name, string Date)> Ended = new(StringComparer.OrdinalIgnoreCase)
    {
        [".NETFramework,Version=v4.0"] = (".NET Framework 4", "2016-01-12"),
        [".NETFramework,Version=v4.5"] = (".NET Framework 4.5", "2016-01-12"),
        [".NETFramework,Version=v4.5.1"] = (".NET Framework 4.5.1", "2016-01-12"),
        [".NETFramework,Version=v4.5.2"] = (".NET Framework 4.5.2", "2022-04-26"),
        [".NETFramework,Version=v4.6"] = (".NET Framework 4.6", "2022-04-26"),
        [".NETFramework,Version=v4.6.1"] = (".NET Framework 4.6.1", "2022-04-26"),
        [".NETCoreApp,Version=v1.0"] = (".NET Core 1.0", "2019-06-27"),
        [".NETCoreApp,Version=v1.1"] = (".NET Core 1.1", "2019-06-27"),
        [".NETCoreApp,Version=v2.0"] = (".NET Core 2.0", "2018-10-01"),
        [".NETCoreApp,Version=v2.1"] = (".NET Core 2.1", "2021-08-21"),
        [".NETCoreApp,Version=v2.2"] = (".NET Core 2.2", "2019-12-23"),
        [".NETCoreApp,Version=v3.0"] = (".NET Core 3.0", "2020-03-03"),
        [".NETCoreApp,Version=v3.1"] = (".NET Core 3.1", "2022-12-13"),
        [".NETCoreApp,Version=v5.0"] = (".NET 5", "2022-05-10"),
        [".NETCoreApp,Version=v6.0"] = (".NET 6", "2024-11-12"),
        [".NETCoreApp,Version=v7.0"] = (".NET 7", "2024-05-14"),
        [".NETCoreApp,Version=v8.0"] = (".NET 8", "2026-11-10"),
        [".NETCoreApp,Version=v9.0"] = (".NET 9", "2026-11-10"),
    };

    /// <summary>What current .NET does not have of an assembly; null when nothing is known to be missing.</summary>
    /// <param name="reference">Its name, with or without a version after a space.</param>
    public static string? For(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return Names.GetValueOrDefault(NameOf(reference));
    }

    /// <summary>The name in a reference such as <c>System.Data 2.0.0.0</c>.</summary>
    public static string NameOf(string reference)
    {
        var space = reference.LastIndexOf(' ');
        return space > 0 && Version.TryParse(reference.AsSpan(space + 1), out _) ? reference[..space] : reference;
    }

    /// <summary>When the support for a target framework ended; null when it has not, or when that cannot be said in one date.</summary>
    /// <param name="targetFramework">For example <c>.NETFramework,Version=v4.0,Profile=Client</c>.</param>
    public static (string Value, IReadOnlyList<string> Limitations)? SupportOf(string targetFramework)
    {
        ArgumentNullException.ThrowIfNull(targetFramework);
        const string Client = ",Profile=Client";
        var name = targetFramework.EndsWith(Client, StringComparison.OrdinalIgnoreCase) ? targetFramework[..^Client.Length] : targetFramework;
        if (!Ended.TryGetValue(name, out var ended))
            return null;
        var limitations = new List<string> { SourceLimit };
        if (name.StartsWith(".NETFramework", StringComparison.OrdinalIgnoreCase))
            limitations.Add(InPlaceLimit);
        if (ended.Name == ".NET Framework 4.6")
            limitations.Add(Ltsc2015Limit);
        return ($"Microsoft's support for {ended.Name} ended on {ended.Date}.", limitations);
    }
}
