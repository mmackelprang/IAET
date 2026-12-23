namespace Prybar.Core.Utilities;

/// <summary>Marks in an address that was put together from the parts of an expression in code.</summary>
public static class AddressText
{
    /// <summary>Stands for a part that the program fills in.</summary>
    public const string Placeholder = "{\u2026}";

    /// <summary>At the end of an address that goes on in a way that could not be read.</summary>
    public const string EndNotRead = "{\u2026end-not-read}";
}
