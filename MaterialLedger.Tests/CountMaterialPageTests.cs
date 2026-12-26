using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Census;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Models;
using MaterialLedger.Web.Pages.Census;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

/// <summary>The one form for counting material, which keeps its slot and material between items.</summary>
[Trait("Category", "Integration")]
public class CountMaterialPageTests(SqlServerTestDatabaseFixture fixture) : IClassFixture<SqlServerTestDatabaseFixture>
{
    private static async Task<(int UserId, long SpecId, long SlotId)> SeedAsync(MaterialLedgerDbContext db)
    {
        var tag = Guid.NewGuid().ToString("N")[..12];
        var user = new AppUser { Username = $"t_{tag}", DisplayName = "T", Role = AppUserRole.Programmer, IsActive = true, PasswordHash = "x" };
        var spec = new MaterialSpec { MaterialFamily = $"Steel-{tag}", Grade = "A36", ThicknessIn = 0.25m, DisplayName = "A36 1/4", IsActive = true };
        var slot = new InventoryLocation
        {
            LocationCode = $"R-{tag}:S01", DisplayName = "S01", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true,
            ParentInventoryLocation = new InventoryLocation { LocationCode = $"R-{tag}", DisplayName = "Rack", LocationType = InventoryLocationType.Rack, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true }
        };
        db.AddRange(user, spec, slot);
        await db.SaveChangesAsync();
        return (user.AppUserId, spec.MaterialSpecId, slot.InventoryLocationId);
    }

    private static NewOpeningBalanceModel NewModel(MaterialLedgerDbContext db, int userId)
    {
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test")) };
        return new(db, new OpeningBalanceService(db, new OperationLogGuard(db)))
        {
            CorrelationId = Guid.NewGuid(),
            PageContext = new PageContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    [Theory]
    [InlineData(1, false, InventoryItemKind.FullSheet)]
    [InlineData(4, false, InventoryItemKind.FullSheetBundle)]
    [InlineData(0, true, InventoryItemKind.Drop)] // the quantity field is hidden for a drop
    public async Task Saving_returns_to_the_same_slot_and_material_for_the_next_item(int quantity, bool isDrop, InventoryItemKind expectedKind)
    {
        await using var db = fixture.CreateContext();
        var (userId, specId, slotId) = await SeedAsync(db);
        var model = NewModel(db, userId);
        (model.LocationId, model.ExistingMaterialSpecId, model.Quantity, model.IsDrop, model.UsableWidthIn, model.UsableLengthIn) = (slotId, specId, quantity, isDrop, 48, 96);

        var redirect = Assert.IsType<RedirectToPageResult>(await model.OnPostAsync());

        Assert.Equal(slotId, redirect.RouteValues!["locationId"]);
        Assert.Equal(specId, redirect.RouteValues["materialSpecId"]);
        var item = await db.InventoryItems.SingleAsync(x => x.InventoryLocationId == slotId);
        Assert.Equal((expectedKind, (decimal)Math.Max(1, quantity)), (item.ItemKind, item.QuantityOnHand));
        Assert.Contains(item.PublicItemCode, (string)model.TempData["CountMessage"]!);

        var next = NewModel(db, userId);
        await next.OnGetAsync(slotId, specId, null);
        Assert.Equal((slotId, specId, 1m, null), (next.LocationId, next.ExistingMaterialSpecId, next.Quantity, next.UsableWidthIn));
        Assert.Equal(item.InventoryItemId, Assert.Single(next.InSlot!.Items).InventoryItemId);
    }

    [Fact]
    public async Task A_repeated_submit_saves_one_item_and_a_changed_one_is_refused()
    {
        await using var db = fixture.CreateContext();
        var (userId, specId, slotId) = await SeedAsync(db);
        var id = Guid.NewGuid();
        async Task<IActionResult> Post(decimal quantity)
        {
            var model = NewModel(db, userId);
            (model.CorrelationId, model.LocationId, model.ExistingMaterialSpecId, model.Quantity) = (id, slotId, specId, quantity);
            return await model.OnPostAsync();
        }

        Assert.IsType<RedirectToPageResult>(await Post(2));
        Assert.IsType<RedirectToPageResult>(await Post(2));
        Assert.IsType<PageResult>(await Post(3));

        Assert.Equal(2m, (await db.InventoryItems.SingleAsync(x => x.InventoryLocationId == slotId)).QuantityOnHand);
    }

    [Theory]
    [InlineData(48d, null)]
    [InlineData(null, 96d)]
    [InlineData(-1d, 96d)]
    public async Task Half_a_size_is_refused(double? width, double? length)
    {
        await using var db = fixture.CreateContext();
        var (userId, specId, slotId) = await SeedAsync(db);
        var model = NewModel(db, userId);
        (model.LocationId, model.ExistingMaterialSpecId, model.UsableWidthIn, model.UsableLengthIn) = (slotId, specId, (decimal?)width, (decimal?)length);

        Assert.IsType<PageResult>(await model.OnPostAsync());

        Assert.Contains("both a width and a length", model.Error);
        Assert.False(await db.InventoryItems.AnyAsync(x => x.InventoryLocationId == slotId));
    }

    [Fact]
    public async Task A_missing_slot_or_a_number_that_did_not_parse_saves_nothing()
    {
        await using var db = fixture.CreateContext();
        var (userId, specId, slotId) = await SeedAsync(db);
        var noSlot = NewModel(db, userId);
        noSlot.ExistingMaterialSpecId = specId;
        var badNumber = NewModel(db, userId);
        (badNumber.LocationId, badNumber.ExistingMaterialSpecId) = (slotId, specId);
        badNumber.ModelState.AddModelError(nameof(badNumber.Quantity), "not a number");

        Assert.IsType<PageResult>(await noSlot.OnPostAsync());
        Assert.IsType<PageResult>(await badNumber.OnPostAsync());

        Assert.NotNull(noSlot.Error);
        Assert.NotNull(badNumber.Error);
        Assert.False(await db.InventoryItems.AnyAsync(x => x.MaterialSpecId == specId));
    }
}
