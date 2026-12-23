namespace Prybar.Native.DotNet;

/// <summary>
/// The names of the assemblies that come with .NET itself, from the folders of the .NET Framework 4.5 to 4.8 and of
/// .NET Core 2.2 to .NET 10. Packages of Microsoft use the same public keys, so only these lists tell them apart.
/// </summary>
internal static class DotNetNames
{
    private static HashSet<string> Names(string names) => new(names.Split(' '), StringComparer.OrdinalIgnoreCase);

    public static readonly HashSet<string> Framework = Names(
        "Accessibility CustomMarshalers ISymWrapper Microsoft.Activities.Build Microsoft.CSharp Microsoft.JScript Microsoft.VisualBasic Microsoft.VisualBasic.Compatibility "
        + "Microsoft.VisualBasic.Compatibility.Data Microsoft.VisualC Microsoft.VisualC.STLCLR PresentationBuildTasks PresentationCore PresentationFramework "
        + "PresentationFramework.Aero PresentationFramework.Aero2 PresentationFramework.AeroLite PresentationFramework.Classic PresentationFramework.Luna "
        + "PresentationFramework.Royale ReachFramework System System.Activities System.Activities.Core.Presentation System.Activities.DurableInstancing "
        + "System.Activities.Presentation System.AddIn System.AddIn.Contract System.ComponentModel.Composition System.ComponentModel.Composition.Registration "
        + "System.ComponentModel.DataAnnotations System.Configuration System.Configuration.Install System.Core System.Data System.Data.DataSetExtensions System.Data.Entity "
        + "System.Data.Entity.Design System.Data.Linq System.Data.OracleClient System.Data.Services System.Data.Services.Client System.Data.Services.Design System.Data.SqlXml "
        + "System.Deployment System.Design System.Device System.Diagnostics.Tracing System.DirectoryServices System.DirectoryServices.AccountManagement "
        + "System.DirectoryServices.Protocols System.Drawing System.Drawing.Design System.Dynamic System.EnterpriseServices System.EnterpriseServices.Thunk "
        + "System.EnterpriseServices.Wrapper System.IO.Compression System.IO.Compression.FileSystem System.IO.Log System.IdentityModel System.IdentityModel.Selectors "
        + "System.IdentityModel.Services System.Management System.Management.Instrumentation System.Messaging System.Net System.Net.Http System.Net.Http.WebRequest "
        + "System.Numerics System.Printing System.Reflection.Context System.Runtime.Caching System.Runtime.DurableInstancing System.Runtime.Remoting "
        + "System.Runtime.Serialization System.Runtime.Serialization.Formatters.Soap System.Security System.ServiceModel System.ServiceModel.Activation "
        + "System.ServiceModel.Activities System.ServiceModel.Channels System.ServiceModel.Discovery System.ServiceModel.Routing System.ServiceModel.Web System.ServiceProcess "
        + "System.Speech System.Transactions System.Web System.Web.Abstractions System.Web.ApplicationServices System.Web.DataVisualization System.Web.DataVisualization.Design "
        + "System.Web.DynamicData System.Web.DynamicData.Design System.Web.Entity System.Web.Entity.Design System.Web.Extensions System.Web.Extensions.Design System.Web.Mobile "
        + "System.Web.RegularExpressions System.Web.Routing System.Web.Services System.Windows System.Windows.Controls.Ribbon System.Windows.Forms "
        + "System.Windows.Forms.DataVisualization System.Windows.Forms.DataVisualization.Design System.Windows.Input.Manipulations System.Windows.Presentation "
        + "System.Workflow.Activities System.Workflow.ComponentModel System.Workflow.Runtime System.WorkflowServices System.Xaml System.Xml System.Xml.Linq "
        + "System.Xml.Serialization UIAutomationClient UIAutomationClientsideProviders UIAutomationProvider UIAutomationTypes WindowsBase WindowsFormsIntegration XamlBuildTask "
        + "mscorlib sysglobl");

    public static readonly HashSet<string> Core = Names(
        "Microsoft.CSharp Microsoft.VisualBasic Microsoft.VisualBasic.Core Microsoft.Win32.Primitives Microsoft.Win32.Registry System System.AppContext System.Buffers "
        + "System.Collections System.Collections.Concurrent System.Collections.Immutable System.Collections.NonGeneric System.Collections.Specialized System.ComponentModel "
        + "System.ComponentModel.Annotations System.ComponentModel.DataAnnotations System.ComponentModel.EventBasedAsync System.ComponentModel.Primitives "
        + "System.ComponentModel.TypeConverter System.Configuration System.Console System.Core System.Data System.Data.Common System.Data.DataSetExtensions "
        + "System.Diagnostics.Contracts System.Diagnostics.Debug System.Diagnostics.DiagnosticSource System.Diagnostics.FileVersionInfo System.Diagnostics.Process "
        + "System.Diagnostics.StackTrace System.Diagnostics.TextWriterTraceListener System.Diagnostics.Tools System.Diagnostics.TraceSource System.Diagnostics.Tracing "
        + "System.Drawing System.Drawing.Primitives System.Dynamic.Runtime System.Formats.Asn1 System.Formats.Tar System.Globalization System.Globalization.Calendars "
        + "System.Globalization.Extensions System.IO System.IO.Compression System.IO.Compression.Brotli System.IO.Compression.FileSystem System.IO.Compression.ZipFile "
        + "System.IO.FileSystem System.IO.FileSystem.AccessControl System.IO.FileSystem.DriveInfo System.IO.FileSystem.Primitives System.IO.FileSystem.Watcher "
        + "System.IO.IsolatedStorage System.IO.MemoryMappedFiles System.IO.Pipelines System.IO.Pipes System.IO.Pipes.AccessControl System.IO.UnmanagedMemoryStream System.Linq "
        + "System.Linq.AsyncEnumerable System.Linq.Expressions System.Linq.Parallel System.Linq.Queryable System.Memory System.Net System.Net.Http System.Net.Http.Json "
        + "System.Net.HttpListener System.Net.Mail System.Net.NameResolution System.Net.NetworkInformation System.Net.Ping System.Net.Primitives System.Net.Quic "
        + "System.Net.Requests System.Net.Security System.Net.ServerSentEvents System.Net.ServicePoint System.Net.Sockets System.Net.WebClient System.Net.WebHeaderCollection "
        + "System.Net.WebProxy System.Net.WebSockets System.Net.WebSockets.Client System.Numerics System.Numerics.Vectors System.ObjectModel System.Private.CoreLib "
        + "System.Private.DataContractSerialization System.Private.Uri System.Private.Xml System.Private.Xml.Linq System.Reflection System.Reflection.DispatchProxy "
        + "System.Reflection.Emit System.Reflection.Emit.ILGeneration System.Reflection.Emit.Lightweight System.Reflection.Extensions System.Reflection.Metadata "
        + "System.Reflection.Primitives System.Reflection.TypeExtensions System.Resources.Reader System.Resources.ResourceManager System.Resources.Writer System.Runtime "
        + "System.Runtime.CompilerServices.Unsafe System.Runtime.CompilerServices.VisualC System.Runtime.Extensions System.Runtime.Handles System.Runtime.InteropServices "
        + "System.Runtime.InteropServices.JavaScript System.Runtime.InteropServices.RuntimeInformation System.Runtime.InteropServices.WindowsRuntime System.Runtime.Intrinsics "
        + "System.Runtime.Loader System.Runtime.Numerics System.Runtime.Serialization System.Runtime.Serialization.Formatters System.Runtime.Serialization.Json "
        + "System.Runtime.Serialization.Primitives System.Runtime.Serialization.Xml System.Security System.Security.AccessControl System.Security.Claims "
        + "System.Security.Cryptography System.Security.Cryptography.Algorithms System.Security.Cryptography.Cng System.Security.Cryptography.Csp "
        + "System.Security.Cryptography.Encoding System.Security.Cryptography.OpenSsl System.Security.Cryptography.Primitives System.Security.Cryptography.X509Certificates "
        + "System.Security.Principal System.Security.Principal.Windows System.Security.SecureString System.ServiceModel.Web System.ServiceProcess System.Text.Encoding "
        + "System.Text.Encoding.CodePages System.Text.Encoding.Extensions System.Text.Encodings.Web System.Text.Json System.Text.RegularExpressions System.Threading "
        + "System.Threading.AccessControl System.Threading.Channels System.Threading.Overlapped System.Threading.Tasks System.Threading.Tasks.Dataflow "
        + "System.Threading.Tasks.Extensions System.Threading.Tasks.Parallel System.Threading.Thread System.Threading.ThreadPool System.Threading.Timer System.Transactions "
        + "System.Transactions.Local System.ValueTuple System.Web System.Web.HttpUtility System.Windows System.Xml System.Xml.Linq System.Xml.ReaderWriter "
        + "System.Xml.Serialization System.Xml.XDocument System.Xml.XPath System.Xml.XPath.XDocument System.Xml.XmlDocument System.Xml.XmlSerializer WindowsBase netstandard");

    /// <summary>
    /// WPF and Windows Forms on .NET. The other files in that folder, such as System.Drawing.Common, are packages too, which
    /// programs without a window can use.
    /// </summary>
    public static readonly HashSet<string> Desktop = Names(
        "Accessibility DirectWriteForwarder Microsoft.VisualBasic.Forms PresentationCore PresentationFramework PresentationFramework-SystemCore "
        + "PresentationFramework-SystemData PresentationFramework-SystemDrawing PresentationFramework-SystemXml PresentationFramework-SystemXmlLinq PresentationFramework.Aero "
        + "PresentationFramework.Aero2 PresentationFramework.AeroLite PresentationFramework.Classic PresentationFramework.Fluent PresentationFramework.Luna "
        + "PresentationFramework.Royale PresentationUI ReachFramework System.Design System.Drawing.Design System.Printing System.Private.Windows.Core "
        + "System.Private.Windows.GdiPlus System.Windows.Controls.Ribbon System.Windows.Forms System.Windows.Forms.Design System.Windows.Forms.Design.Editors "
        + "System.Windows.Forms.Primitives System.Windows.Input.Manipulations System.Windows.Presentation System.Windows.Primitives System.Xaml UIAutomationClient "
        + "UIAutomationClientSideProviders UIAutomationProvider UIAutomationTypes WindowsFormsIntegration");
}
