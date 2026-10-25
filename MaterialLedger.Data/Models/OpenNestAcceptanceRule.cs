namespace MaterialLedger.Data.Models;

/// <summary>
/// Which catalog materials an OpenNest material + grade may be cut from, whatever its thickness.
/// <see cref="ExternalKey"/> is <c>OpenNestMaterialKey.ForRule</c> (<c>{material}|{grade}</c>).
/// Entries are tried in <see cref="OpenNestAcceptanceEntry.Rank"/> order, 1 being preferred.
/// </summary>
public class OpenNestAcceptanceRule
{
    public long OpenNestAcceptanceRuleId { get; set; }
    public string ExternalKey { get; set; } = string.Empty;
    public List<OpenNestAcceptanceEntry> Entries { get; set; } = [];
    public DateTime UpdatedAtUtc { get; set; }
    public int UpdatedBy { get; set; }
    public AppUser? UpdatedByUser { get; set; }
}

/// <summary>
/// One acceptable catalog material: family, grade and finish matched exactly (blank means the
/// catalog has none), optionally limited to a thickness range in inches (inclusive).
/// </summary>
public class OpenNestAcceptanceEntry
{
    public long OpenNestAcceptanceEntryId { get; set; }
    public long OpenNestAcceptanceRuleId { get; set; }
    public OpenNestAcceptanceRule? Rule { get; set; }
    public int Rank { get; set; }
    public string MaterialFamily { get; set; } = string.Empty;
    public string? Grade { get; set; }
    public string? Finish { get; set; }
    public decimal? MinThicknessIn { get; set; }
    public decimal? MaxThicknessIn { get; set; }
}
