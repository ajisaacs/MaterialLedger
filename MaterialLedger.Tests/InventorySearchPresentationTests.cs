using MaterialLedger.Data;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Web.Pages.Inventory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Xunit;

namespace MaterialLedger.Tests;

[Trait("Category", "Integration")]
public class InventorySearchPresentationTests(SqlServerTestDatabaseFixture fixture) : IClassFixture<SqlServerTestDatabaseFixture>
{
    private static async Task<(string Tag, InventoryItem Sheet, InventoryItem Bundle, InventoryItem Drop)> SeedAsync(MaterialLedgerDbContext db)
    {
        var tag = Guid.NewGuid().ToString("N")[..12];
        var user = new AppUser { Username = $"t_{tag}", DisplayName = "T", Role = AppUserRole.Operator, IsActive = true, PasswordHash = "x" };
        var spec = new MaterialSpec { MaterialFamily = $"Steel-{tag}", Grade = "A36", Finish = "P&O", ThicknessIn = 0.25m, DisplayName = "A36 1/4", IsActive = true };
        var slot = new InventoryLocation { LocationCode = $"R-{tag}:S01", DisplayName = "S01", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        InventoryItem Item(InventoryItemKind kind, decimal quantity, decimal width, decimal length) => new()
        {
            PublicItemCode = $"T-{Guid.NewGuid():N}"[..20], MaterialSpec = spec, InventoryLocation = slot, ItemKind = kind, Status = InventoryItemStatus.Available,
            QuantityOnHand = quantity, UsableWidthIn = width, UsableLengthIn = length, ShapeClassification = ShapeClassification.Rectangular,
            LastObservedAtUtc = DateTime.UtcNow, LastObservedByUser = user
        };
        var (sheet, bundle, drop) = (Item(InventoryItemKind.FullSheet, 1, 48, 96), Item(InventoryItemKind.FullSheetBundle, 5, 60, 120), Item(InventoryItemKind.Drop, 1, 20, 30));
        db.AddRange(sheet, bundle, drop);
        await db.SaveChangesAsync();
        return (tag, sheet, bundle, drop);
    }

    private static async Task<SearchModel> SearchAsync(MaterialLedgerDbContext db, Action<SearchModel> choose)
    {
        var model = new SearchModel(new InventoryQueryService(db, 90)) { PageContext = new PageContext { HttpContext = new DefaultHttpContext() } };
        choose(model);
        await model.OnGetAsync();
        return model;
    }

    private static long[] Ids(SearchModel model) => model.Results.Select(x => x.InventoryItemId).Order().ToArray();

    [Fact]
    public async Task Kind_separates_full_sheets_from_drops()
    {
        await using var db = fixture.CreateContext();
        var (tag, sheet, bundle, drop) = await SeedAsync(db);

        Assert.Equal([sheet.InventoryItemId, bundle.InventoryItemId], Ids(await SearchAsync(db, x => (x.Q, x.Kind) = (tag, StockKind.Sheets))));
        Assert.Equal([drop.InventoryItemId], Ids(await SearchAsync(db, x => (x.Q, x.Kind) = (tag, StockKind.Drops))));
        Assert.Equal(3, Ids(await SearchAsync(db, x => x.Q = tag)).Length);
    }

    [Theory]
    [InlineData(96, 48, 2)]  // the 48 x 96 sheet, turned
    [InlineData(48, 96, 2)]
    [InlineData(50, 96, 1)]  // too wide for it either way
    [InlineData(100, null, 1)]
    [InlineData(null, 25, 3)]
    public async Task Size_matches_stock_lying_either_way_round(int? width, int? length, int expected)
    {
        await using var db = fixture.CreateContext();
        var (tag, _, _, _) = await SeedAsync(db);

        var model = await SearchAsync(db, x => (x.Q, x.MinUsableWidthIn, x.MinUsableLengthIn) = (tag, width, length));

        Assert.Equal(expected, model.Results.Count);
    }

    [Fact]
    public async Task Links_that_name_a_material_or_slot_show_up_in_the_search_box()
    {
        await using var db = fixture.CreateContext();
        var (tag, sheet, _, _) = await SeedAsync(db);

        var byMaterial = await SearchAsync(db, x => (x.MaterialFamily, x.Grade, x.Finish, x.ThicknessIn) = ($"Steel-{tag}", "A36", "P&O", 0.25m));
        var bySlot = await SearchAsync(db, x => x.LocationCode = $"R-{tag}:S01");
        var outOfStock = await SearchAsync(db, x => (x.Q, x.ThicknessIn) = (tag, 7.5m));

        Assert.Equal($"Steel-{tag} A36 P&O", byMaterial.Q);
        Assert.Equal(3, byMaterial.Results.Count);
        Assert.Equal($"R-{tag}:S01", bySlot.Q);
        Assert.Contains(sheet.InventoryItemId, Ids(bySlot));
        Assert.Contains(7.5m, outOfStock.Thicknesses);
        Assert.Empty(outOfStock.Results);
    }
}
