using MaterialLedger.Data;
using MaterialLedger.Data.Closeout;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

[Trait("Category", "Integration")]
public class DirectUseServiceTests(SqlServerTestDatabaseFixture fixture) : IClassFixture<SqlServerTestDatabaseFixture>
{
    private static DirectUseService Service(MaterialLedgerDbContext db)
    {
        var log = new OperationLogGuard(db);
        return new(db, log, new ReservationService(db, log, 90), new CloseoutService(db, log), new InventoryAdjustmentService(db, log), 90);
    }

    private static async Task<(int UserId, InventoryItem Item)> SeedAsync(MaterialLedgerDbContext db, InventoryItemKind kind, decimal quantity = 1, int daysSinceSeen = 0)
    {
        var tag = Guid.NewGuid().ToString("N")[..12];
        var user = new AppUser { Username = $"t_{tag}", DisplayName = "T", Role = AppUserRole.Operator, IsActive = true, PasswordHash = "x" };
        var spec = new MaterialSpec { MaterialFamily = $"Steel-{tag}", Grade = "A36", ThicknessIn = 0.25m, DisplayName = "A36 1/4", IsActive = true };
        var slot = new InventoryLocation { LocationCode = $"S-{tag}", DisplayName = "S", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        db.AddRange(user, spec, slot);
        await db.SaveChangesAsync();
        var item = new InventoryItem
        {
            PublicItemCode = $"T-{tag}", MaterialSpecId = spec.MaterialSpecId, InventoryLocationId = slot.InventoryLocationId, ItemKind = kind,
            Status = InventoryItemStatus.Available, QuantityOnHand = quantity, UsableWidthIn = 48, UsableLengthIn = 96, ShapeClassification = ShapeClassification.Rectangular,
            LastObservedAtUtc = DateTime.UtcNow.AddDays(-daysSinceSeen), LastObservedBy = user.AppUserId
        };
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        return (user.AppUserId, item);
    }

    private static UseStockRequest Use(InventoryItem item, int quantity = 1, params UsableDropRequest[] drops) =>
        new(item.InventoryItemId, item.RowVersion.ToArray(), quantity, drops, "JOB-9", ReservationEquipment.Laser, null);

    private static Task<List<MaterialReservation>> HoldsAsync(MaterialLedgerDbContext db, InventoryItem item) =>
        db.MaterialReservations.AsNoTracking().Where(x => x.InventoryItemId == item.InventoryItemId).ToListAsync();

    [Fact]
    public async Task Using_several_bundle_sheets_consumes_each_and_records_the_drops_once()
    {
        await using var db = fixture.CreateContext();
        var (userId, item) = await SeedAsync(db, InventoryItemKind.FullSheetBundle, 5);
        var request = Use(item, 3, new UsableDropRequest(10, 20, item.InventoryLocationId), new UsableDropRequest(12, 30, item.InventoryLocationId));
        var correlationId = Guid.NewGuid();

        var result = await Service(db).UseAsync(correlationId, request, userId);
        var repeated = await Service(db).UseAsync(correlationId, request, userId); // double click

        db.ChangeTracker.Clear();
        Assert.Equal(2, result.DropCodes.Count);
        Assert.Equal(result.DropCodes, repeated.DropCodes);
        var after = await db.InventoryItems.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        Assert.Equal((2m, InventoryItemStatus.Available), (after.QuantityOnHand, after.Status));
        var holds = await HoldsAsync(db, item);
        Assert.Equal(3, holds.Count);
        Assert.All(holds, x => Assert.Equal((ReservationStatus.ClosedConsumed, "JOB-9"), (x.Status, x.DrawingId)));
        Assert.Equal(-3m, await db.MaterialTransactions.Where(x => x.InventoryItemId == item.InventoryItemId).SumAsync(x => x.QuantityDelta));
        Assert.Equal(2, await db.InventoryItems.CountAsync(x => result.DropCodes.Contains(x.PublicItemCode) && x.Status == InventoryItemStatus.Available));
    }

    [Fact]
    public async Task Using_the_last_bundle_sheet_takes_the_bundle_out_of_stock()
    {
        await using var db = fixture.CreateContext();
        var (userId, item) = await SeedAsync(db, InventoryItemKind.FullSheetBundle, 1);

        await Service(db).UseAsync(Guid.NewGuid(), Use(item), userId);

        Assert.Equal((0m, InventoryItemStatus.Depleted), (item.QuantityOnHand, item.Status));
    }

    [Fact]
    public async Task Stock_nobody_confirmed_lately_can_be_used_by_whoever_cut_it()
    {
        await using var db = fixture.CreateContext();
        var (userId, item) = await SeedAsync(db, InventoryItemKind.Drop, daysSinceSeen: 200);

        await Service(db).UseAsync(Guid.NewGuid(), Use(item), userId);

        Assert.Equal(InventoryItemStatus.Depleted, item.Status);
    }

    [Fact]
    public async Task A_failure_on_the_last_sheet_leaves_nothing_behind()
    {
        await using var db = fixture.CreateContext();
        var (userId, item) = await SeedAsync(db, InventoryItemKind.FullSheetBundle, 5, daysSinceSeen: 200);
        var correlationId = Guid.NewGuid();

        // The slot is only checked when the last sheet's drop is stored.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service(db).UseAsync(correlationId, Use(item, 3, new UsableDropRequest(10, 20, long.MaxValue)), userId));

        Assert.Empty(db.ChangeTracker.Entries());
        var after = await db.InventoryItems.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        Assert.Equal(5m, after.QuantityOnHand);
        Assert.True(MaterialFreshness.IsStale(after.LastObservedAtUtc, 90));
        Assert.Empty(await HoldsAsync(db, item));
        Assert.False(await db.MaterialTransactions.AnyAsync(x => x.InventoryItemId == item.InventoryItemId));
        Assert.False(await db.OperationLogs.AnyAsync(x => x.CorrelationId == correlationId));
    }

    [Fact]
    public async Task The_same_form_arriving_twice_at_once_is_recorded_once_and_both_succeed()
    {
        await using var db = fixture.CreateContext();
        for (var round = 0; round < 10; round++)
        {
            var (userId, item) = await SeedAsync(db, InventoryItemKind.FullSheetBundle, 5);
            var request = Use(item);
            var correlationId = Guid.NewGuid();
            async Task<UseStockResult> Send()
            {
                await using var own = fixture.CreateContext();
                return await Service(own).UseAsync(correlationId, request, userId);
            }

            await Task.WhenAll(Task.Run(Send), Task.Run(Send));

            Assert.Equal(4m, await db.InventoryItems.Where(x => x.InventoryItemId == item.InventoryItemId).Select(x => x.QuantityOnHand).SingleAsync());
            Assert.Single(await HoldsAsync(db, item));
        }
    }

    [Fact]
    public async Task People_using_different_items_at_once_do_not_fail_each_other()
    {
        await using var db = fixture.CreateContext();
        for (var round = 0; round < 10; round++)
        {
            var seeded = new[] { await SeedAsync(db, InventoryItemKind.FullSheet), await SeedAsync(db, InventoryItemKind.FullSheet) };
            await Task.WhenAll(seeded.Select(x => Task.Run(async () =>
            {
                await using var own = fixture.CreateContext();
                await Service(own).UseAsync(Guid.NewGuid(), Use(x.Item), x.UserId);
            })));
        }
    }

    [Fact]
    public async Task Sheets_held_for_other_work_cannot_be_used()
    {
        await using var db = fixture.CreateContext();
        var (userId, item) = await SeedAsync(db, InventoryItemKind.FullSheetBundle, 2);
        var holds = new ReservationService(db, new OperationLogGuard(db), 90);
        await holds.CreateReservationAsync(Guid.NewGuid(), new CreateReservationRequest(item.InventoryItemId, "OTHER", null, null, null, null, null, null, null), userId);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(db).UseAsync(Guid.NewGuid(), Use(item, 2), userId));

        var hold = Assert.Single(await HoldsAsync(db, item));
        Assert.Equal(ReservationStatus.Approved, hold.Status);
    }

    [Fact]
    public async Task Quarantined_or_changed_items_cannot_be_used()
    {
        await using var db = fixture.CreateContext();
        var (userId, item) = await SeedAsync(db, InventoryItemKind.FullSheet);
        var shown = Use(item);
        item.Status = InventoryItemStatus.Quarantined;
        await db.SaveChangesAsync();
        var current = Use(item);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(db).UseAsync(Guid.NewGuid(), shown, userId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(db).UseAsync(Guid.NewGuid(), current, userId));

        Assert.Empty(await HoldsAsync(db, item));
    }
}
