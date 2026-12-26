namespace MaterialLedger.Data.Inventory;

/// <summary>A sheet's usable size is either unknown or a full width and length; half a size cannot be shown or nested on.</summary>
public static class SheetSize
{
    public const string Error = "Enter both a width and a length greater than zero, or leave both blank if the size is unknown.";

    public static bool IsValid(decimal? widthIn, decimal? lengthIn) =>
        (widthIn is null && lengthIn is null) || (widthIn > 0 && lengthIn > 0);
}
