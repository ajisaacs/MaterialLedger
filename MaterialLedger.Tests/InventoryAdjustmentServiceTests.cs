using MaterialLedger.Data;
using MaterialLedger.Data.Exceptions;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

[Trait("Category", "Integration")]
public class InventoryAdjustmentServiceTests(SqlServerTestDatabaseFixture fixture) : IClassFixture<SqlServerTestDatabaseFixture>
{
    private sealed record Seed(int UserId, long SlotId, long OtherSlotId, long RackId, long SpecId, string Tag);

    private static async Task<Seed> SeedAsync(MaterialLedgerDbContext db)
    {
        var tag = Guid.NewGuid().ToString("N")[..12];
        var user = new AppUser { Username = $"t_{tag}", DisplayName = "T", Role = AppUserRole.Programmer, IsActive = true, PasswordHash = "x" };
        var spec = new MaterialSpec { MaterialFamily = $"Steel-{tag}", Grade = "A36", Finish = "P&O", ThicknessIn = 0.25m, DisplayName = "A36 P&O 1/4", IsActive = true };
        var rack = new InventoryLocation { LocationCode = $"R-{tag}", DisplayName = $"Rack {tag}", LocationType = InventoryLocationType.Rack, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        db.AddRange(user, spec, rack);
        await db.SaveChangesAsync();
        var slots = new[] { "S01", "S02" }.Select(code => new InventoryLocation
        {
            LocationCode = $"R-{tag}:{code}", DisplayName = code, LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf,
            ParentInventoryLocationId = rack.InventoryLocationId, IsActive = true
        }).ToArray();
        db.AddRange(slots.Cast<object>());
        await db.SaveChangesAsync();
        return new Seed(user.AppUserId, slots[0].InventoryLocationId, slots[1].InventoryLocationId, rack.InventoryLocationId, spec.MaterialSpecId, tag);
    }

    private static async Task<InventoryItem> AddItemAsync(MaterialLedgerDbContext db, Seed seed, InventoryItemKind kind = InventoryItemKind.FullSheetBundle,
        decimal quantity = 5, InventoryItemStatus status = InventoryItemStatus.Available, int daysSinceSeen = 0)
    {
        var item = new InventoryItem
        {
            PublicItemCode = $"T-{Guid.NewGuid():N}"[..20], MaterialSpecId = seed.SpecId, InventoryLocationId = seed.SlotId, ItemKind = kind, Status = status,
            QuantityOnHand = kind == InventoryItemKind.FullSheetBundle ? quantity : 1, UsableWidthIn = 48, UsableLengthIn = 96,
            ShapeClassification = ShapeClassification.Rectangular, LastObservedAtUtc = DateTime.UtcNow.AddDays(-daysSinceSeen), LastObservedBy = seed.UserId
        };
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        return item;
    }

    private static InventoryAdjustmentService Service(MaterialLedgerDbContext db) => new(db, new OperationLogGuard(db));
    private static ReservationService Holds(MaterialLedgerDbContext db) => new(db, new OperationLogGuard(db), 90);
    private static Task HoldAsync(MaterialLedgerDbContext db, InventoryItem item, int userId) =>
        Holds(db).CreateReservationAsync(Guid.NewGuid(), new CreateReservationRequest(item.InventoryItemId, "J", null, null, null, null, null, null, null), userId);

    private static Task<MaterialTransaction> LastTransactionAsync(MaterialLedgerDbContext db, InventoryItem item) =>
        db.MaterialTransactions.Where(x => x.InventoryItemId == item.InventoryItemId).OrderByDescending(x => x.MaterialTransactionId).FirstAsync();

    [Fact]
    public async Task ConfirmStillHere_makes_stale_stock_holdable_and_closes_its_attention_item_for_good()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var item = await AddItemAsync(db, seed, daysSinceSeen: 120);
        var exceptions = new MaterialExceptionService(db, new OperationLogGuard(db), 90, 1);
        await exceptions.ScanAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => HoldAsync(db, item, seed.UserId));

        var correlationId = Guid.NewGuid();
        await Service(db).ConfirmStillHereAsync(correlationId, [item.InventoryItemId], seed.UserId);
        await Service(db).ConfirmStillHereAsync(correlationId, [item.InventoryItemId], seed.UserId); // double click

        await exceptions.ScanAsync();
        Assert.Equal(MaterialExceptionStatus.Fixed, (await db.MaterialExceptions.SingleAsync(x => x.InventoryItemId == item.InventoryItemId)).Status);
        var transaction = await db.MaterialTransactions.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        Assert.Equal((MaterialTransactionType.Adjustment, 0m, InventoryAdjustmentService.StillHereReason), (transaction.TransactionType, transaction.QuantityDelta, transaction.ReasonCode));
        await HoldAsync(db, item, seed.UserId);
    }

    [Fact]
    public async Task ConfirmStillHere_confirms_nothing_when_one_item_has_left_stock()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var stale = await AddItemAsync(db, seed, daysSinceSeen: 120);
        var gone = await AddItemAsync(db, seed, status: InventoryItemStatus.Scrapped);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service(db).ConfirmStillHereAsync(Guid.NewGuid(), [stale.InventoryItemId, gone.InventoryItemId], seed.UserId));

        db.ChangeTracker.Clear();
        Assert.True(MaterialFreshness.IsStale((await db.InventoryItems.FindAsync(stale.InventoryItemId))!.LastObservedAtUtc, 90));
    }

    [Fact]
    public async Task Move_changes_the_slot_of_a_held_item_and_records_where_it_came_from()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var item = await AddItemAsync(db, seed, InventoryItemKind.FullSheet);
        await HoldAsync(db, item, seed.UserId);

        await Service(db).MoveAsync(Guid.NewGuid(), item.InventoryItemId, item.RowVersion.ToArray(), seed.OtherSlotId, null, seed.UserId);

        db.ChangeTracker.Clear();
        var after = await db.InventoryItems.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        Assert.Equal((seed.OtherSlotId, InventoryItemStatus.Reserved), (after.InventoryLocationId, after.Status));
        var transaction = await LastTransactionAsync(db, item);
        Assert.Equal((MaterialTransactionType.Transfer, (long?)seed.SlotId), (transaction.TransactionType, transaction.RelatedInventoryLocationId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => // a rack is not a slot
            Service(db).MoveAsync(Guid.NewGuid(), item.InventoryItemId, after.RowVersion.ToArray(), seed.RackId, null, seed.UserId));
    }

    [Fact]
    public async Task Correct_records_the_difference_and_refuses_to_undercut_open_holds()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var item = await AddItemAsync(db, seed, quantity: 5);

        await Service(db).CorrectAsync(Guid.NewGuid(), item.InventoryItemId, item.RowVersion.ToArray(), 3, 60, 120, "recount", seed.UserId);

        Assert.Equal((3m, 60m, 120m), (item.QuantityOnHand, item.UsableWidthIn!.Value, item.UsableLengthIn!.Value));
        var transaction = await LastTransactionAsync(db, item);
        Assert.Equal((-2m, "Corrected: 5 → 3, 48 × 96 → 60 × 120"), (transaction.QuantityDelta, transaction.ReasonCode));

        await HoldAsync(db, item, seed.UserId);
        await HoldAsync(db, item, seed.UserId);
        Task Correct(decimal quantity, decimal width) =>
            Service(db).CorrectAsync(Guid.NewGuid(), item.InventoryItemId, item.RowVersion.ToArray(), quantity, width, 120, null, seed.UserId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Correct(1, 60)); // two are held
        await Assert.ThrowsAsync<InvalidOperationException>(() => Correct(3, 48)); // work is planned on 60
        await Correct(2, 60);
        Assert.Equal(2m, item.QuantityOnHand);
    }

    [Theory]
    [InlineData(InventoryItemKind.FullSheet, 2d, 48d, 96d)]   // single piece
    [InlineData(InventoryItemKind.FullSheetBundle, 0d, 48d, 96d)]
    [InlineData(InventoryItemKind.FullSheetBundle, 1.5d, 48d, 96d)]
    [InlineData(InventoryItemKind.FullSheetBundle, 5d, 48d, null)]
    [InlineData(InventoryItemKind.FullSheetBundle, 5d, -1d, 96d)]
    [InlineData(InventoryItemKind.Drop, 1d, null, null)]
    public async Task Correct_rejects_impossible_values(InventoryItemKind kind, double quantity, double? width, double? length)
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var item = await AddItemAsync(db, seed, kind);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(db).CorrectAsync(
            Guid.NewGuid(), item.InventoryItemId, item.RowVersion.ToArray(), (decimal)quantity, (decimal?)width, (decimal?)length, null, seed.UserId));

        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task ReleaseFromQuarantine_returns_the_item_to_stock_and_does_not_reopen()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var item = await AddItemAsync(db, seed, InventoryItemKind.Drop, status: InventoryItemStatus.Quarantined);
        var exceptions = new MaterialExceptionService(db, new OperationLogGuard(db), 90, 1);
        await exceptions.ScanAsync();

        await Service(db).ReleaseFromQuarantineAsync(Guid.NewGuid(), item.InventoryItemId, item.RowVersion.ToArray(), null, seed.UserId);

        await exceptions.ScanAsync();
        Assert.Equal(InventoryItemStatus.Available, item.Status);
        Assert.Equal(MaterialExceptionStatus.Fixed, (await db.MaterialExceptions.SingleAsync(x => x.InventoryItemId == item.InventoryItemId)).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service(db).ReleaseFromQuarantineAsync(Guid.NewGuid(), item.InventoryItemId, item.RowVersion.ToArray(), null, seed.UserId));
    }

    [Fact]
    public async Task Remove_empties_the_item_but_not_while_it_is_held()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var free = await AddItemAsync(db, seed, quantity: 4);
        var held = await AddItemAsync(db, seed, InventoryItemKind.FullSheet);
        await HoldAsync(db, held, seed.UserId);

        await Service(db).RemoveAsync(Guid.NewGuid(), free.InventoryItemId, free.RowVersion.ToArray(), StockRemovalReason.Scrapped, null, seed.UserId);

        Assert.Equal((0m, InventoryItemStatus.Scrapped), (free.QuantityOnHand, free.Status));
        var transaction = await LastTransactionAsync(db, free);
        Assert.Equal((MaterialTransactionType.Scrap, -4m), (transaction.TransactionType, transaction.QuantityDelta));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service(db).RemoveAsync(Guid.NewGuid(), held.InventoryItemId, held.RowVersion.ToArray(), StockRemovalReason.NotFound, null, seed.UserId));
        Assert.Equal(InventoryItemStatus.Reserved, held.Status);
    }

    [Fact]
    public async Task An_action_from_an_out_of_date_page_changes_nothing()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var item = await AddItemAsync(db, seed);
        var shown = item.RowVersion.ToArray();
        await Service(db).ConfirmStillHereAsync(Guid.NewGuid(), [item.InventoryItemId], seed.UserId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service(db).RemoveAsync(Guid.NewGuid(), item.InventoryItemId, shown, StockRemovalReason.NotFound, null, seed.UserId));

        Assert.Equal(5m, item.QuantityOnHand);
    }

    [Fact]
    public async Task Text_search_matches_every_word_across_material_location_and_item_code()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var item = await AddItemAsync(db, seed);
        var stale = await AddItemAsync(db, seed, daysSinceSeen: 120);
        var query = new InventoryQueryService(db, 90);
        async Task<long[]> Search(string text, bool availableOnly = true, bool staleOnly = false) =>
            (await query.SearchAsync(new InventoryFilter(null, null, null, null, null, null, null, null, availableOnly, SearchText: text, StaleOnly: staleOnly)))
            .Select(x => x.InventoryItemId).ToArray();

        Assert.Equal([item.InventoryItemId], await Search($"a36 {seed.Tag}"));
        Assert.Equal([item.InventoryItemId], await Search($"r-{seed.Tag}:s01"));
        Assert.Equal([item.InventoryItemId], await Search($"  Rack   {seed.Tag} p&o "));
        Assert.Equal([item.InventoryItemId], await Search(item.PublicItemCode));
        Assert.Empty(await Search($"304 {seed.Tag}"));
        Assert.Empty(await Search($"% {seed.Tag}")); // wildcards are plain text
        Assert.Equal([stale.InventoryItemId], await Search(seed.Tag, availableOnly: false, staleOnly: true));
    }
}
