namespace Prybar.Specification;

/// <summary>What a person calls the kinds of facts, for a count or a heading.</summary>
public static class FactNames
{
    public static string Of(FactKind kind) => kind switch
    {
        FactKind.Table => "database tables",
        FactKind.Procedure => "database procedures",
        FactKind.SqlText => "SQL texts",
        FactKind.Argument => "arguments",
        FactKind.Message => "messages",
        FactKind.Failure => "errors and exit codes",
        FactKind.Step => "orders of steps",
        FactKind.Setting => "settings",
        FactKind.Metadata => "versions and build data",
        FactKind.Reference => "references",
        FactKind.NativeCall => "native calls",
        FactKind.Address => "addresses",
        FactKind.Platform => "notes on the .NET version",
        FactKind.Code => "facts added by an agent",
        _ => kind.ToString(),
    };
}
