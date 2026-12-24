using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Prybar.Specification.Facts;

/// <summary>Finds which argument of a new exception is its message. Only for types whose constructors are known.</summary>
internal static class ExceptionTexts
{
    private const int MaxDepth = 20;

    // Checked by making one with each public constructor of .NET Framework 4. A test checks the plain ones in this .NET.

    /// <summary>The first argument of these is the message.</summary>
    internal static readonly Dictionary<string, string> MessageFirst = ByType(
        ("System", "Exception SystemException ApplicationException AccessViolationException AggregateException AppDomainUnloadedException ArgumentException ArithmeticException ArrayTypeMismatchException "
            + "BadImageFormatException DataMisalignedException DivideByZeroException DllNotFoundException EntryPointNotFoundException FieldAccessException FormatException IndexOutOfRangeException "
            + "InsufficientExecutionStackException InsufficientMemoryException InvalidCastException InvalidOperationException InvalidProgramException InvalidTimeZoneException MemberAccessException "
            + "MethodAccessException NotFiniteNumberException NotImplementedException NotSupportedException NullReferenceException OperationCanceledException OutOfMemoryException OverflowException "
            + "PlatformNotSupportedException RankException StackOverflowException TimeoutException TimeZoneNotFoundException TypeAccessException TypeLoadException TypeUnloadedException "
            + "UnauthorizedAccessException UriFormatException"),
        ("System.Collections.Generic", "KeyNotFoundException"),
        ("System.ComponentModel", "InvalidAsynchronousStateException WarningException"),
        ("System.ComponentModel.DataAnnotations", "ValidationException"),
        ("System.Configuration", "ConfigurationException ConfigurationErrorsException SettingsPropertyIsReadOnlyException SettingsPropertyNotFoundException SettingsPropertyWrongTypeException"),
        ("System.Configuration.Provider", "ProviderException"),
        ("System.Data", "DataException ConstraintException DBConcurrencyException DeletedRowInaccessibleException DuplicateNameException EvaluateException InRowChangingEventException "
            + "InvalidConstraintException InvalidExpressionException MissingPrimaryKeyException NoNullAllowedException ReadOnlyException RowNotInTableException StrongTypingException "
            + "SyntaxErrorException VersionNotFoundException"),
        ("System.Data.Linq", "ChangeConflictException ForeignKeyReferenceAlreadyHasValueException"),
        ("System.Data.SqlTypes", "SqlTypeException SqlNullValueException SqlTruncateException SqlNotFilledException SqlAlreadyFilledException"),
        ("System.IO", "IOException DirectoryNotFoundException DriveNotFoundException EndOfStreamException FileLoadException FileNotFoundException InternalBufferOverflowException InvalidDataException "
            + "PathTooLongException PipeException"),
        ("System.IO.IsolatedStorage", "IsolatedStorageException"),
        ("System.Management", "ManagementException"),
        ("System.Net", "ProtocolViolationException WebException"),
        ("System.Net.Http", "HttpRequestException"),
        ("System.Net.NetworkInformation", "PingException"),
        ("System.Reflection", "AmbiguousMatchException CustomAttributeFormatException InvalidFilterCriteriaException TargetException TargetInvocationException TargetParameterCountException"),
        ("System.Resources", "MissingManifestResourceException MissingSatelliteAssemblyException"),
        ("System.Runtime.InteropServices", "ExternalException COMException InvalidComObjectException InvalidOleVariantTypeException MarshalDirectiveException SafeArrayRankMismatchException "
            + "SafeArrayTypeMismatchException SEHException"),
        ("System.Runtime.Remoting", "RemotingException RemotingTimeoutException ServerException"),
        ("System.Runtime.Serialization", "SerializationException InvalidDataContractException"),
        ("System.Security", "SecurityException VerificationException"),
        ("System.Security.Authentication", "AuthenticationException InvalidCredentialException"),
        ("System.Security.Principal", "IdentityNotMappedException"),
        ("System.ServiceModel", "ActionNotSupportedException AddressAccessDeniedException AddressAlreadyInUseException CommunicationException CommunicationObjectAbortedException "
            + "CommunicationObjectFaultedException EndpointNotFoundException ProtocolException QuotaExceededException ServerTooBusyException ServiceActivationException"),
        ("System.Text", "DecoderFallbackException EncoderFallbackException"),
        ("System.Text.Json", "JsonException"),
        ("System.Threading", "AbandonedMutexException BarrierPostPhaseException LockRecursionException SemaphoreFullException SynchronizationLockException ThreadInterruptedException "
            + "ThreadStateException WaitHandleCannotBeOpenedException"),
        ("System.Threading.Tasks", "TaskCanceledException TaskSchedulerException"),
        ("System.Transactions", "TransactionException TransactionAbortedException TransactionInDoubtException TransactionManagerCommunicationException TransactionPromotionException"),
        ("System.Web.Services.Protocols", "SoapHeaderException"),
        ("System.Xml", "XmlException"),
        ("System.Xml.Schema", "XmlSchemaException XmlSchemaInferenceException XmlSchemaValidationException"),
        ("System.Xml.XPath", "XPathException"),
        ("System.Xml.Xsl", "XsltException"));

    /// <summary>One argument of these is the message; with more, they can be names, or a format with its value.</summary>
    internal static readonly Dictionary<string, string> MessageAlone = ByType(
        ("System", "MissingFieldException MissingMemberException MissingMethodException"),
        ("System.ComponentModel", "InvalidEnumArgumentException"),
        ("System.Security.Cryptography", "CryptographicException CryptographicUnexpectedOperationException"));

    /// <summary>The message of these is the only text, and a number can stand in front of it.</summary>
    internal static readonly Dictionary<string, string> MessageIsText = ByType(
        ("System.ComponentModel", "Win32Exception"),
        ("System.Net", "HttpListenerException"),
        ("System.Net.Mail", "SmtpException"),
        ("System.Web", "HttpException"));

    /// <summary>The first text of these is the name of a parameter or object; a message comes last.</summary>
    private static readonly Dictionary<string, string> MessageLast = ByType(
        ("System", "ArgumentNullException ArgumentOutOfRangeException ObjectDisposedException DuplicateWaitObjectException"),
        ("System.Globalization", "CultureNotFoundException"));

    /// <summary>Whether the constructor has a text that is not in the message, and that is no known name of a parameter, object or file.</summary>
    public static bool HasOtherText(SourceTypes types, ObjectCreationExpressionSyntax creation, ExpressionSyntax? message)
    {
        if (creation.ArgumentList is not { } list || IsOneOf(types, creation.Type, MessageLast) || (message is not null && types.Resolve(creation.Type) is { Own: null }))
            return false;
        // InvalidEnumArgumentException("value", 1, typeof(Color))
        if (list.Arguments.Count == 3 && IsOneOf(types, creation.Type, MessageAlone))
            return false;
        return list.Arguments.Where(a => a.Expression != message).SelectMany(a => a.DescendantTokens())
            .Any(t => t.Value is string text && !t.IsKind(SyntaxKind.IdentifierToken) && text.Any(char.IsLetter));
    }

    /// <summary>Null when it has no message, or when it is not certain which argument it is.</summary>
    public static ExpressionSyntax? MessageOf(SourceTypes types, ObjectCreationExpressionSyntax creation) =>
        types.Resolve(creation.Type) is { } type ? MessageOf(types, type, creation.ArgumentList, 0) : null;

    private static ExpressionSyntax? MessageOf(SourceTypes types, KnownType type, ArgumentListSyntax? list, int depth)
    {
        if (list is not { ContainsDiagnostics: false, Arguments: { Count: > 0 } arguments } || arguments.Any(a => a.NameColon is not null) || depth > MaxDepth)
            return null;
        if (type.Own is not { } own)
        {
            return IsOneOf(types, type.Syntax!, MessageFirst) || (arguments.Count == 1 && IsOneOf(types, type.Syntax!, MessageAlone)) ? arguments[0].Expression
                : IsOneOf(types, type.Syntax!, MessageIsText) ? arguments.Select(a => a.Expression).FirstOrDefault(a => IsText(types, a) == true)
                : arguments.Count > 1 && IsOneOf(types, type.Syntax!, MessageLast) ? arguments[^1].Expression
                : null;
        }

        // An exception of the program passes its message on to its base class, or shows something else.
        if (types.FindMember(own, "Message") is not null)
            return null;
        var constructors = own.Parts.SelectMany(p => (p.Node as TypeDeclarationSyntax)?.Members.OfType<ConstructorDeclarationSyntax>().Select(c => (p.File, Node: c)) ?? [])
            .Where(c => c.Node.ParameterList.Parameters.Count == arguments.Count && !c.Node.Modifiers.Any(SyntaxKind.StaticKeyword)).ToList();
        if (constructors.Count > 1)
            constructors.RemoveAll(c => arguments.Where((a, i) => !CanGet(types, c.Node.ParameterList.Parameters[i], a.Expression)).Any());
        if (constructors is not [var (file, constructor)] || constructor.Initializer is not { } initializer || file.IsChanged(constructor.Span))
            return null;
        var next = initializer.IsKind(SyntaxKind.ThisConstructorInitializer) ? type : types.BasesOf(own).FirstOrDefault(b => b.Own is not { IsInterface: true });
        if (next is null || MessageOf(types, next, initializer.ArgumentList, depth + 1) is not { } passed || CodeText.Bare(passed) is not IdentifierNameSyntax name)
            return null;
        var index = constructor.ParameterList.Parameters.IndexOf(p => p.Identifier.ValueText == name.Identifier.ValueText);
        return index < 0 ? null : arguments[index].Expression;
    }

    /// <summary>Whether a parameter can get the value. In doubt it can.</summary>
    private static bool CanGet(SourceTypes types, ParameterSyntax parameter, ExpressionSyntax value)
    {
        if (parameter.Type is not { } declared || types.Resolve(declared) is not { Own: null } || declared.ToString() is "object" or "object?")
            return true;
        return IsText(types, value) is not { } isText || isText == IsString(declared);
    }

    /// <summary>Null when the syntax does not show it.</summary>
    private static bool? IsText(SourceTypes types, ExpressionSyntax value)
    {
        value = CodeText.Bare(value);
        while (value is BinaryExpressionSyntax sum && sum.IsKind(SyntaxKind.AddExpression))
        {
            if (CodeText.Bare(sum.Right) is InterpolatedStringExpressionSyntax || CodeText.Literal(sum.Right) is not null)
                return true;
            value = CodeText.Bare(sum.Left);
        }
        if (value is InterpolatedStringExpressionSyntax || CodeText.Literal(value) is not null || CodeText.Read(types, value) is not null)
            return true;
        if (value.Parent is BinaryExpressionSyntax || value.IsKind(SyntaxKind.NullLiteralExpression) || value.IsKind(SyntaxKind.DefaultLiteralExpression))
            return null;
        if (value is LiteralExpressionSyntax)
            return false;
        // A type of the program can have a conversion.
        return types.TypeOf(value) is { Own: null, Syntax: { } type } && type.ToString() is not ("object" or "object?") ? IsString(type) : null;
    }

    private static bool IsString(TypeSyntax type) => type.ToString().TrimEnd('?') is "string" or "String" or "System.String";

    private static bool IsOneOf(SourceTypes types, TypeSyntax type, Dictionary<string, string> known) =>
        SourceTypes.LastPart(type)?.Identifier.ValueText is { } name && known.TryGetValue(name, out var space) && types.IsLibraryType(type, name, space);

    private static Dictionary<string, string> ByType(params (string Space, string Names)[] types) =>
        types.SelectMany(t => t.Names.Split(' ').Select(n => (n, t.Space))).ToDictionary(t => t.n, t => t.Space, StringComparer.Ordinal);
}
