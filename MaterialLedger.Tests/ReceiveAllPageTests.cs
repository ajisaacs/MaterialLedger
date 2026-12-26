using System.Net;
using MaterialLedger.Data.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

/// <summary>The receive-an-order page as a browser posts it, on real SQL Server.</summary>
[Trait("Category", "Integration")]
public sealed class ReceiveAllPageTests(SqlServerTestDatabaseFixture fixture) : IClassFixture<SqlServerTestDatabaseFixture>
{
    [Fact]
    public async Task One_default_slot_receives_every_row_without_its_own_and_planned_rows_keep_theirs()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        var order = await seed.AddOrderAsync(db, 10m, 4m);
        await PlanAsync(db, order.Lines[0], seed.SlotB, 6m, seed.UserId);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var url = $"/PurchaseOrders/ReceiveAll/{order.PurchaseOrderId}";

        var html = await client.GetStringAsync(url);
        Assert.Contains("Put everything in", html);
        Assert.Contains($"<optgroup label=\"{seed.RackName}\">", html);
        var form = new RenderedForm(html, "receive-form");
        for (var i = 0; i < 3; i++) Assert.Equal("true", form[$"Rows[{i}].Selected"]);
        Assert.Equal("", form["Rows[1].LocationId"]);
        form["DefaultLocationId"] = seed.SlotA.InventoryLocationId.ToString();

        var page = await ReadAsync(await form.PostAsync(client, url));

        var items = await ItemsAsync(seed.SpecId);
        Assert.Equal([(6m, seed.SlotB.InventoryLocationId), (4m, seed.SlotA.InventoryLocationId), (4m, seed.SlotA.InventoryLocationId)],
            items.Select(x => (x.QuantityOnHand, x.InventoryLocationId)));
        Assert.All(items, x => Assert.Contains($"<strong>{x.PublicItemCode}</strong> in slot", page));
        Assert.Contains($"<strong>{seed.SlotA.LocationCode}</strong>", page);
        Assert.Contains($"<strong>{seed.SlotB.LocationCode}</strong>", page);
        Assert.DoesNotContain("class=\"receive-form\"", page);
    }

    [Fact]
    public async Task Rows_filled_by_the_default_slot_stay_marked_after_an_error_and_hand_picked_ones_do_not()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        var order = await seed.AddOrderAsync(db, 10m, 4m);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var url = $"/PurchaseOrders/ReceiveAll/{order.PurchaseOrderId}";
        var form = new RenderedForm(await client.GetStringAsync(url), "receive-form");
        form["DefaultLocationId"] = seed.SlotA.InventoryLocationId.ToString();
        form["Rows[1].LocationId"] = seed.SlotA.InventoryLocationId.ToString();
        form["Rows[0].Quantity"] = form["Rows[1].Quantity"] = "0";

        var page = await ReadAsync(await form.PostAsync(client, url));

        var again = new RenderedForm(page, "receive-form");
        Assert.Equal("true", again["Rows[0].SlotFromDefault"], ignoreCase: true);
        Assert.Equal("false", again["Rows[1].SlotFromDefault"], ignoreCase: true);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, $"data-filled=\"{seed.SlotA.InventoryLocationId}\""));
        Assert.Empty(await ItemsAsync(seed.SpecId));
    }

    [Fact]
    public async Task Ticked_row_without_any_slot_is_refused_then_fixed_without_receiving_the_other_row_twice()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        var order = await seed.AddOrderAsync(db, 10m, 4m);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var url = $"/PurchaseOrders/ReceiveAll/{order.PurchaseOrderId}";
        var form = new RenderedForm(await client.GetStringAsync(url), "receive-form");
        form["Rows[0].LocationId"] = seed.SlotA.InventoryLocationId.ToString();
        form["Rows[0].IsQuarantined"] = "true";
        form["Rows[0].Notes"] = "bent corner";

        var page = await ReadAsync(await form.PostAsync(client, url));

        Assert.Contains("Choose a location.", page);
        Assert.Contains("Some rows were received", page);
        var first = Assert.Single(await ItemsAsync(seed.SpecId));
        var second = new RenderedForm(page, "receive-form");
        Assert.Equal(form["Rows[0].CorrelationId"], second["Rows[0].CorrelationId"]);
        Assert.Equal(form["Rows[1].CorrelationId"], second["Rows[1].CorrelationId"]);

        second["DefaultLocationId"] = seed.SlotB.InventoryLocationId.ToString();
        page = await ReadAsync(await second.PostAsync(client, url));

        Assert.DoesNotContain("role=\"alert\"", page);
        var items = await ItemsAsync(seed.SpecId);
        Assert.Equal(2, items.Count);
        Assert.Equal(first.PublicItemCode, items[0].PublicItemCode);
        Assert.Equal(seed.SlotB.InventoryLocationId, items[1].InventoryLocationId);
        Assert.All(items, x => Assert.Contains(x.PublicItemCode, page));
    }

    [Fact]
    public async Task Row_received_through_the_default_slot_is_not_received_again_when_the_default_changes()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        var order = await seed.AddOrderAsync(db, 10m, 4m);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var url = $"/PurchaseOrders/ReceiveAll/{order.PurchaseOrderId}";
        var form = new RenderedForm(await client.GetStringAsync(url), "receive-form");
        form["DefaultLocationId"] = seed.SlotA.InventoryLocationId.ToString();
        form["Rows[1].Quantity"] = "abc";

        var page = await ReadAsync(await form.PostAsync(client, url));

        Assert.Contains("Quantity must be a whole number of at least 1.", page);
        Assert.Single(await ItemsAsync(seed.SpecId));
        var second = new RenderedForm(page, "receive-form");
        Assert.Equal(seed.SlotA.InventoryLocationId.ToString(), second["Rows[0].LocationId"]);
        second["DefaultLocationId"] = seed.SlotB.InventoryLocationId.ToString();
        second["Rows[1].Quantity"] = "4";
        page = await ReadAsync(await second.PostAsync(client, url));
        await second.PostAsync(client, url);

        Assert.DoesNotContain("role=\"alert\"", page);
        Assert.Equal([10m, 4m], (await ItemsAsync(seed.SpecId)).Select(x => x.QuantityOnHand));
    }

    [Fact]
    public async Task Unticked_row_is_left_alone_and_unreadable_cost_is_reported()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        var order = await seed.AddOrderAsync(db, 10m, 4m);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var url = $"/PurchaseOrders/ReceiveAll/{order.PurchaseOrderId}";
        var form = new RenderedForm(await client.GetStringAsync(url), "receive-form");
        form["DefaultLocationId"] = seed.SlotA.InventoryLocationId.ToString();
        form["Rows[0].Selected"] = "false";
        form["Rows[1].CostPerUnit"] = "five";

        var page = await ReadAsync(await form.PostAsync(client, url));

        Assert.Contains("Cost per unit must be a number.", page);
        Assert.Empty(await ItemsAsync(seed.SpecId));
    }

    [Fact]
    public async Task Planned_slot_that_is_no_longer_active_still_shows_and_is_not_replaced_by_the_default()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        var order = await seed.AddOrderAsync(db, 10m);
        await PlanAsync(db, order.Lines[0], seed.SlotB, 10m, seed.UserId);
        seed.SlotB.IsActive = false;
        await db.SaveChangesAsync();
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var url = $"/PurchaseOrders/ReceiveAll/{order.PurchaseOrderId}";
        var form = new RenderedForm(await client.GetStringAsync(url), "receive-form");
        form["DefaultLocationId"] = seed.SlotA.InventoryLocationId.ToString();

        await form.PostAsync(client, url);

        Assert.Equal(seed.SlotB.InventoryLocationId, Assert.Single(await ItemsAsync(seed.SpecId)).InventoryLocationId);
    }

    private async Task<List<InventoryItem>> ItemsAsync(long specId)
    {
        await using var db = fixture.CreateContext();
        return await db.InventoryItems.Where(x => x.MaterialSpecId == specId).OrderBy(x => x.InventoryItemId).ToListAsync();
    }

    private static async Task PlanAsync(Data.MaterialLedgerDbContext db, PurchaseOrderLine line, InventoryLocation slot, decimal quantity, int userId)
    {
        db.PurchaseOrderLineAllocations.Add(new PurchaseOrderLineAllocation
        {
            PurchaseOrderLineId = line.PurchaseOrderLineId, InventoryLocationId = slot.InventoryLocationId,
            QuantityPlanned = quantity, CreatedAtUtc = DateTime.UtcNow, CreatedBy = userId
        });
        await db.SaveChangesAsync();
    }

    private static async Task<string> ReadAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }
}
