using System.Net;
using MaterialLedger.Data.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

/// <summary>Receiving a delivery from the entry page to the receipt, as a browser posts it, on real SQL Server.</summary>
[Trait("Category", "Integration")]
public sealed class ReceivingPageTests(SqlServerTestDatabaseFixture fixture) : IClassFixture<SqlServerTestDatabaseFixture>
{
    private const string FormUrl = "/Receiving/NewReceipt";

    [Fact]
    public async Task Entry_page_lists_only_orders_with_material_left_and_offers_receiving_without_one()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        var open = await seed.AddOrderAsync(db, 10m, 4m);
        open.Lines[0].QuantityReceived = 7m;
        open.Lines[0].Status = PurchaseOrderLineStatus.PartiallyReceived;
        var received = await seed.AddOrderAsync(db, 5m);
        received.Lines[0].QuantityReceived = 5m;
        received.Lines[0].Status = PurchaseOrderLineStatus.Received;
        var cancelled = await seed.AddOrderAsync(db, 5m);
        cancelled.Lines[0].Status = PurchaseOrderLineStatus.Cancelled;
        await db.SaveChangesAsync();
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);

        var page = WebUtility.HtmlDecode(await client.GetStringAsync("/Receiving/SelectLocation"));

        Assert.Contains($"href=\"/PurchaseOrders/ReceiveAll/{open.PurchaseOrderId}\"", page);
        Assert.Contains("7 left to receive", page);
        Assert.DoesNotContain(received.PurchaseOrderNumber, page);
        Assert.DoesNotContain(cancelled.PurchaseOrderNumber, page);
        Assert.Contains("href=\"/Receiving/NewReceipt\"", page);
    }

    [Fact]
    public async Task Operators_still_cannot_open_the_receiving_pages()
    {
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(1, "Operator");

        foreach (var url in new[] { "/Receiving/SelectLocation", FormUrl, "/Receiving/Success", "/PurchaseOrders/Create", "/PurchaseOrders/ReceiveAll/1" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
    }

    [Theory]
    [InlineData("1", InventoryItemKind.FullSheet)]
    [InlineData("2", InventoryItemKind.FullSheetBundle)]
    public async Task Receipt_without_a_slot_in_the_link_uses_the_slot_on_the_form_and_infers_the_kind(string quantity, InventoryItemKind kind)
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var html = await client.GetStringAsync(FormUrl);
        Assert.Contains($"<optgroup label=\"{seed.RackName}\">", html);
        var form = FillWithoutOrder(html, seed, quantity);

        var response = await form.PostAsync(client, FormUrl);
        await form.PostAsync(client, FormUrl);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var item = Assert.Single(await ItemsAsync(seed.SpecId));
        Assert.Equal(kind, item.ItemKind);
        Assert.Equal(seed.SlotA.InventoryLocationId, item.InventoryLocationId);
        var success = WebUtility.HtmlDecode(await client.GetStringAsync(response.Headers.Location));
        Assert.Contains(item.PublicItemCode, success);
        Assert.Contains($"href=\"/Receiving/NewReceipt?locationId={seed.SlotA.InventoryLocationId}\"", success);
        Assert.DoesNotContain("Back to order", success);
    }

    [Theory]
    [InlineData("LocationId", "", "Choose a location.")]
    [InlineData("Quantity", "abc", "Quantity must be a whole number of at least 1.")]
    [InlineData("Quantity", "", "Quantity must be a whole number of at least 1.")]
    [InlineData("UsableWidthIn", "wide", "Usable width must be a number.")]
    [InlineData("UsableWidthIn", "48", "Enter both a width and a length")]
    [InlineData("CostPerUnit", "five", "Cost per unit must be a number.")]
    [InlineData("PurchaseOrderNumber", "", "Enter the PO number.")]
    public async Task Missing_or_unreadable_value_is_reported_and_the_form_is_kept(string field, string value, string message)
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var form = FillWithoutOrder(await client.GetStringAsync(FormUrl), seed, "3");
        form["HeatLotNumber"] = "H-77";
        form[field] = value;

        var response = await form.PostAsync(client, FormUrl);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains(message, page);
        var again = new RenderedForm(page, "receive-form");
        Assert.Equal(form["CorrelationId"], again["CorrelationId"]);
        Assert.Equal("H-77", again["HeatLotNumber"]);
        Assert.Empty(await ItemsAsync(seed.SpecId));
    }

    [Fact]
    public async Task Order_line_link_goes_straight_to_the_form_and_the_order_values_win_over_posted_ones()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        var other = await ReceivingSeed.CreateAsync(db);
        var order = await seed.AddOrderAsync(db, 10m);
        order.Lines[0].QuantityReceived = 4m;
        order.Lines[0].Status = PurchaseOrderLineStatus.PartiallyReceived;
        await db.SaveChangesAsync();
        var lineId = order.Lines[0].PurchaseOrderLineId;
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);

        Assert.Contains($"href=\"{FormUrl}?poLineId={lineId}\"", await client.GetStringAsync($"/PurchaseOrders/Details/{order.PurchaseOrderId}"));
        var oldLink = await client.GetAsync($"/Receiving/SelectLocation?poLineId={lineId}");
        Assert.Equal($"{FormUrl}?poLineId={lineId}", oldLink.Headers.Location?.ToString());

        var url = $"{FormUrl}?locationId={seed.SlotB.InventoryLocationId}&poLineId={lineId}";
        var html = await client.GetStringAsync(url);
        Assert.Contains("Reference values are locked to the PO", html);
        var form = new RenderedForm(html, "receive-form");
        Assert.Equal("6", form["Quantity"]);
        Assert.Equal(seed.SlotB.InventoryLocationId.ToString(), form["LocationId"]);
        Assert.False(form.Has("ExistingMaterialSpecId"));
        form["ExistingMaterialSpecId"] = other.SpecId.ToString();
        form["VendorId"] = other.Vendor.VendorId.ToString();
        form["PurchaseOrderNumber"] = "SOMETHING-ELSE";
        form["CostPerUnit"] = "999";
        form["UsableWidthIn"] = "1";

        var response = await form.PostAsync(client, url);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Empty(await ItemsAsync(other.SpecId));
        var item = Assert.Single(await ItemsAsync(seed.SpecId));
        Assert.Equal(6m, item.QuantityOnHand);
        Assert.Equal(48m, item.UsableWidthIn);
        Assert.Equal(order.PurchaseOrderNumber, item.SheetLot!.PurchaseOrderNumber);
        Assert.Equal(seed.Vendor.VendorId, item.SheetLot.VendorId);
        Assert.Equal(5.25m, item.SheetLot.CostPerUnit);
        var success = await client.GetStringAsync(response.Headers.Location);
        Assert.Contains($"href=\"/PurchaseOrders/Details/{order.PurchaseOrderId}\"", success);
        Assert.Contains($"href=\"/Receiving/NewReceipt?locationId={seed.SlotB.InventoryLocationId}\"", success);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(48, null)] // half or zero sizes, as older orders could have
    [InlineData(48, 0)]
    [InlineData(0, 0)]
    public async Task Size_and_cost_missing_from_the_order_can_be_entered_when_its_line_is_received(int? orderedWidth, int? orderedLength)
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        var order = await seed.AddOrderAsync(db, 3m);
        (order.Lines[0].UsableWidthIn, order.Lines[0].UsableLengthIn, order.Lines[0].UnitPrice) = (orderedWidth, orderedLength, null);
        await db.SaveChangesAsync();
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);

        if (orderedWidth is not null)
        {
            var all = new RenderedForm(await client.GetStringAsync($"/PurchaseOrders/ReceiveAll/{order.PurchaseOrderId}"), "receive-form");
            all["DefaultLocationId"] = seed.SlotA.InventoryLocationId.ToString();
            var refused = await all.PostAsync(client, $"/PurchaseOrders/ReceiveAll/{order.PurchaseOrderId}");
            Assert.Contains("only part of this size", await refused.Content.ReadAsStringAsync());
            Assert.Empty(await ItemsAsync(seed.SpecId));
        }

        var url = $"{FormUrl}?poLineId={order.Lines[0].PurchaseOrderLineId}";
        var form = new RenderedForm(await client.GetStringAsync(url), "receive-form");
        form["LocationId"] = seed.SlotA.InventoryLocationId.ToString();
        form["UsableWidthIn"] = "60";
        form["UsableLengthIn"] = "120";
        form["CostPerUnit"] = "7.5";

        Assert.Equal(HttpStatusCode.Redirect, (await form.PostAsync(client, url)).StatusCode);

        var item = Assert.Single(await ItemsAsync(seed.SpecId));
        Assert.Equal((60m, 120m, 7.5m), (item.UsableWidthIn, item.UsableLengthIn, item.SheetLot!.CostPerUnit));
    }

    [Fact]
    public async Task Stock_already_saved_with_half_a_size_can_still_be_listed_and_opened()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        var item = new InventoryItem
        {
            PublicItemCode = $"T-{Guid.NewGuid():N}"[..20], MaterialSpecId = seed.SpecId, InventoryLocationId = seed.SlotA.InventoryLocationId, ItemKind = InventoryItemKind.FullSheet,
            Status = InventoryItemStatus.Available, QuantityOnHand = 1, UsableWidthIn = 48, ShapeClassification = ShapeClassification.Rectangular,
            LastObservedAtUtc = DateTime.UtcNow, LastObservedBy = seed.UserId
        };
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);

        Assert.Contains(item.PublicItemCode, await client.GetStringAsync($"/Inventory/Search?Q={item.PublicItemCode}"));
        Assert.Contains(item.PublicItemCode, await client.GetStringAsync($"/Inventory/Details/{item.InventoryItemId}"));
    }

    private static RenderedForm FillWithoutOrder(string html, ReceivingSeed seed, string quantity)
    {
        var form = new RenderedForm(html, "receive-form")
        {
            ["LocationId"] = seed.SlotA.InventoryLocationId.ToString(),
            ["ExistingMaterialSpecId"] = seed.SpecId.ToString(),
            ["Quantity"] = quantity,
            ["PurchaseOrderNumber"] = "SLIP-1"
        };
        return form;
    }

    private async Task<List<InventoryItem>> ItemsAsync(long specId)
    {
        await using var db = fixture.CreateContext();
        return await db.InventoryItems.Include(x => x.SheetLot).Where(x => x.MaterialSpecId == specId).ToListAsync();
    }
}
