using Xunit;

namespace MaterialLedger.Tests;

public sealed class ReceivingEntryPresentationTests
{
    [Fact]
    public void Control_board_separates_delivery_receipt_from_existing_material_count()
    {
        var page = ReadPage("Index.cshtml");

        Assert.Contains("Receive delivery", page);
        Assert.Contains("asp-page=\"/Receiving/SelectLocation\"", page);
        Assert.Contains("Count material", page);
        Assert.Contains("asp-page=\"/Census/NewOpeningBalance\"", page);
    }

    [Fact]
    public void Navigation_offers_delivery_receipt_and_existing_material_count_as_distinct_actions()
    {
        var layout = ReadPage("Shared", "_PrimaryNav.cshtml");

        Assert.Contains("Receive delivery", layout);
        Assert.Contains("asp-page=\"/Receiving/SelectLocation\"", layout);
        Assert.Contains("Count material", layout);
        Assert.Contains("asp-page=\"/Census/NewOpeningBalance\"", layout);
    }

    [Fact]
    public void Receiving_entry_page_is_limited_to_delivery_receipt()
    {
        var page = ReadPage("Receiving", "SelectLocation.cshtml");

        Assert.Contains("Receive delivery", page);
        Assert.Contains("asp-page=\"/PurchaseOrders/ReceiveAll\"", page);
        Assert.Contains("asp-page=\"NewReceipt\"", page);
        Assert.DoesNotContain("Record opening balance", page);
        Assert.DoesNotContain("Count material", page);
    }

    [Fact]
    public void Receipt_success_continues_to_delivery_receipt_not_existing_material_count()
    {
        var page = ReadPage("Receiving", "Success.cshtml");

        Assert.Contains("Receive another delivery", page);
        Assert.Contains("asp-page=\"/Receiving/SelectLocation\"", page);
        Assert.DoesNotContain("asp-page=\"/Census/NewOpeningBalance\"", page);
    }

    private static string ReadPage(params string[] pathSegments) => File.ReadAllText(
        Path.Combine(new[] { RepositoryRoot, "MaterialLedger.Web", "Pages" }.Concat(pathSegments).ToArray()));

    private static string RepositoryRoot => Path.GetFullPath(
        "../../../../",
        AppContext.BaseDirectory);
}
