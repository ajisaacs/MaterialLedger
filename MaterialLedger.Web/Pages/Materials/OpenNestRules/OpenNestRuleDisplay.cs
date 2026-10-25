using System.Globalization;
using System.Text.RegularExpressions;
using MaterialLedger.Data.Materials;
using MaterialLedger.Data.Models;

namespace MaterialLedger.Web.Pages.Materials.OpenNestRules;

/// <summary>An approved or proposed exact OpenNest mapping, shown as a rank 0 override.</summary>
public sealed record OpenNestOverrideRow(
    string Material, string Grade, string Thickness, string RuleKey, MaterialSpec? MaterialSpec, ExternalMappingStatus Status);

/// <summary>Splits stored OpenNest keys back into their parts and formats rule entries for display.</summary>
public static class OpenNestRuleDisplay
{
    /// <summary>
    /// The material and grade of an <see cref="OpenNestMaterialKey.ForRule"/> key. The key is already
    /// normalized, so passing the parts back to <c>ForRule</c> gives the same key.
    /// </summary>
    public static (string Material, string Grade) SplitRuleKey(string ruleKey)
    {
        var bar = ruleKey.LastIndexOf('|');
        return bar < 0 ? (ruleKey, string.Empty) : (ruleKey[..bar], ruleKey[(bar + 1)..]);
    }

    public static OpenNestOverrideRow Override(MaterialSpecExternalMapping mapping)
    {
        var bar = mapping.ExternalKey.LastIndexOf('|');
        var ruleKey = bar < 0 ? mapping.ExternalKey : mapping.ExternalKey[..bar];
        var thickness = bar < 0 ? string.Empty : mapping.ExternalKey[(bar + 1)..];
        var (material, grade) = SplitRuleKey(ruleKey);
        return new OpenNestOverrideRow(material, grade, thickness, ruleKey, mapping.MaterialSpec, mapping.Status);
    }

    public static string Name(string material, string grade) =>
        string.IsNullOrEmpty(grade) ? material : $"{material} · {grade}";

    public static string Catalog(string family, string? grade, string? finish) =>
        string.Join(" · ", new[] { family, Blank(grade), Blank(finish) });

    public static string Range(decimal? minIn, decimal? maxIn) => (minIn, maxIn) switch
    {
        (null, null) => "Any thickness",
        ({ } min, null) => $"{Inches(min)} in and up",
        (null, { } max) => $"Up to {Inches(max)} in",
        ({ } min, { } max) => $"{Inches(min)}–{Inches(max)} in",
    };

    public static string Inches(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Blank(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
}

/// <summary>
/// Reads a preview thickness typed as decimal inches (<c>0.0598</c>, <c>.25 in</c>), a fraction
/// (<c>3/16</c>, <c>1 1/4</c>) or a gauge (<c>16ga</c>, <c>16 gauge</c>). A gauge is looked up in the
/// <see cref="GaugeTable"/> for the OpenNest material: aluminum, stainless, otherwise steel sheet
/// and then plate (for <c>3ga</c>).
/// </summary>
public static partial class ThicknessInput
{
    public static bool TryParse(string? text, string? material, out decimal thicknessIn, out string? gaugeLabel)
    {
        thicknessIn = 0;
        gaugeLabel = null;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var value = InchSuffix().Replace(text.Trim().ToLowerInvariant(), string.Empty).Trim();
        if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out thicknessIn))
            return thicknessIn > 0;

        var fraction = Fraction().Match(value);
        if (fraction.Success)
        {
            var whole = fraction.Groups["whole"].Success ? decimal.Parse(fraction.Groups["whole"].Value, CultureInfo.InvariantCulture) : 0m;
            var denominator = decimal.Parse(fraction.Groups["den"].Value, CultureInfo.InvariantCulture);
            if (denominator == 0)
                return false;
            thicknessIn = whole + decimal.Parse(fraction.Groups["num"].Value, CultureInfo.InvariantCulture) / denominator;
            return thicknessIn > 0;
        }

        var gauge = Gauge().Match(value);
        if (!gauge.Success)
            return false;
        var label = $"{int.Parse(gauge.Groups["n"].Value, CultureInfo.InvariantCulture)}ga";
        var entry = TablesFor(material).SelectMany(t => t).FirstOrDefault(e => e.Label == label);
        if (entry is null)
            return false;
        thicknessIn = entry.ThicknessIn;
        gaugeLabel = label;
        return true;
    }

    /// <summary>The gauge labels a preview can use for this material, thinnest last as in the tables.</summary>
    public static IEnumerable<GaugeTable.Entry> Suggestions(string? material) =>
        TablesFor(material).SelectMany(t => t).DistinctBy(e => e.Label);

    private static IEnumerable<GaugeTable.Entry[]> TablesFor(string? material)
    {
        var name = material?.ToLowerInvariant() ?? string.Empty;
        if (name.Contains("alum"))
            return [GaugeTable.Aluminum];
        if (name.Contains("stainless"))
            return [GaugeTable.Stainless, GaugeTable.FractionalPlate];
        return [GaugeTable.Steel, GaugeTable.Plate];
    }

    [GeneratedRegex(@"\s*(""|in\.?|inch(es)?)$")]
    private static partial Regex InchSuffix();

    [GeneratedRegex(@"^(?:(?<whole>\d+)[\s-]+)?(?<num>\d+)/(?<den>\d+)$")]
    private static partial Regex Fraction();

    [GeneratedRegex(@"^(?<n>\d+)\s*(ga|gauge|g)$")]
    private static partial Regex Gauge();
}
