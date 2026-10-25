using MaterialLedger.Web.Pages.Nests;
using Xunit;

namespace MaterialLedger.Tests;

/// <summary>
/// OpenNest's nest header thickness is in the nest's units; the Details page converts it with
/// the units <c>/sheets</c> reports before keying mappings or acceptance rules on it.
/// </summary>
public sealed class NestThicknessUnitsTests
{
    [Theory]
    [InlineData(9.525, "millimeters", 0.375)]   // 3/8 plate
    [InlineData(1.51892, "millimeters", 0.0598)] // 16ga steel
    [InlineData(0.375, "inches", 0.375)]
    [InlineData(0.0598, null, 0.0598)]          // older server: no units means inches
    public void ToInches_converts_only_millimeter_nests(double thickness, string? units, double expected)
    {
        Assert.Equal((decimal)expected, DetailsModel.ToInches((decimal)thickness, units));
    }

    [Fact]
    public void Details_keys_mappings_rules_and_display_on_the_converted_thickness()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "MaterialLedger.sln"))) root = Path.GetDirectoryName(root)!;
        var model = File.ReadAllText(Path.Combine(root, "MaterialLedger.Web", "Pages", "Nests", "Details.cshtml.cs"));
        var page = File.ReadAllText(Path.Combine(root, "MaterialLedger.Web", "Pages", "Nests", "Details.cshtml"));

        Assert.DoesNotContain("Nest.MaterialGrade ?? \"\", Nest.Thickness", model);
        Assert.Contains("MaterialKey(Nest, ThicknessIn)", model);
        Assert.DoesNotContain("Model.Nest.Thickness", page);
        Assert.DoesNotContain("MaterialText(Model.Nest)", page);
        Assert.Contains("ResolveAsync(Nest.Material!, Nest.MaterialGrade, ThicknessIn", model);
        // The record's own units win; /sheets covers a server that predates them.
        Assert.Contains("ToInches(Nest.Thickness, Nest.Units ?? SheetUnits)", model);
    }
}
