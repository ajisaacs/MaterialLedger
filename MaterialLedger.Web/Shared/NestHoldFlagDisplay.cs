namespace MaterialLedger.Web.Shared;

/// <summary>Text for the open-hold badge and the "Nest cut" marker. These only flag; closeout stays a user action.</summary>
public static class NestHoldFlagDisplay
{
    public const string CutMarkerLabel = "Nest cut";
    public const string CutMarkerTitle = "OpenNest marks this nest Has Been Cut while this hold is still open. Close it out once the cut result is known.";
    public const string StatusUnavailableNotice = "OpenNest could not be reached, so holds on cut nests are not flagged.";

    public static string OpenHoldBadge(int count) => count switch
    {
        0 => "No open holds",
        1 => "1 open hold",
        _ => $"{count} open holds",
    };

    public static string OpenHoldBadgeCss(int count) => count > 0 ? "hold-count-badge hold-count-badge-open" : "hold-count-badge";
}
