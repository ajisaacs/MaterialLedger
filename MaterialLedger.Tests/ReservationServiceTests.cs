// MaterialLedger.Tests/ReservationServiceTests.cs
using MaterialLedger.Data;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Pages.Nests;
using MaterialLedger.Web.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

[Trait("Category", "Integration")]
public class ReservationServiceTests : IClassFixture<SqlServerTestDatabaseFixture>
{
    private readonly SqlServerTestDatabaseFixture _fixture;
    public ReservationServiceTests(SqlServerTestDatabaseFixture fixture) => _fixture = fixture;

    private async Task<(int userId, long slotId, long specId)> SeedAsync(MaterialLedgerDbContext db)
    {
        var user = new AppUser { Username = $"t_{Guid.NewGuid():N}", DisplayName = "T", Role = AppUserRole.Programmer, IsActive = true, PasswordHash = "x" };
        var slot = new InventoryLocation { LocationCode = $"SLOT-{Guid.NewGuid():N}"[..30], DisplayName = "Slot", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        var guid = Guid.NewGuid();
        var spec = new MaterialSpec { MaterialFamily = $"Carbon Steel-{guid}"[..30], Grade = $"A36-{guid}"[..30], ThicknessIn = 0.25m, DisplayName = "A36 1/4in", IsActive = true };
        db.AddRange(user, slot, spec);
        await db.SaveChangesAsync();
        return (user.AppUserId, slot.InventoryLocationId, spec.MaterialSpecId);
    }

    private static InventoryItem NewBundle(long slotId, long specId, int observedBy, decimal qty, DateTime? lastObservedAtUtc = null) => new()
    {
        PublicItemCode = $"SHEET-{Guid.NewGuid():N}"[..20],
        MaterialSpecId = specId,
        InventoryLocationId = slotId,
        ItemKind = InventoryItemKind.FullSheetBundle,
        Status = InventoryItemStatus.Available,
        QuantityOnHand = qty,
        ShapeClassification = ShapeClassification.Rectangular,
        LastObservedAtUtc = lastObservedAtUtc ?? DateTime.UtcNow,
        LastObservedBy = observedBy
    };

    private static InventoryItem NewDrop(long slotId, long specId, int observedBy, InventoryItemStatus status = InventoryItemStatus.Available) => new()
    {
        PublicItemCode = $"DROP-{Guid.NewGuid():N}"[..20],
        MaterialSpecId = specId,
        InventoryLocationId = slotId,
        ItemKind = InventoryItemKind.Drop,
        Status = status,
        QuantityOnHand = status == InventoryItemStatus.Depleted ? 0 : 1,
        UsableWidthIn = 12m,
        UsableLengthIn = 24m,
        ShapeClassification = ShapeClassification.Rectangular,
        LastObservedAtUtc = DateTime.UtcNow,
        LastObservedBy = observedBy
    };

    private static CreateReservationRequest RequestFor(long itemId) =>
        new(itemId, "JOB-1", "DWG-1", "A", ReservationEquipment.Laser, null, null, null, null);

    private static CreateReservationRequest OpenNestRequestFor(long itemId, Guid nestId, string nestName) =>
        new(itemId, null, null, null, ReservationEquipment.Laser, null, null, null, null,
            OpenNestNestId: nestId, NestName: nestName);

    [Fact]
    public async Task CreateReservationAsync_Available_HoldsTheItemReadyForCutting()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);

        var result = await service.CreateReservationAsync(Guid.NewGuid(), RequestFor(item.InventoryItemId), userId);

        var reservation = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == result.Result.MaterialReservationId);
        Assert.Equal(ReservationStatus.Approved, reservation.Status);
        Assert.Equal(userId, reservation.ApprovedBy);
        Assert.NotNull(reservation.ApprovedAtUtc);
        Assert.Equal(1, reservation.ReservedQuantity);
        var txns = await db.MaterialTransactions.Where(x => x.MaterialReservationId == reservation.MaterialReservationId).ToListAsync();
        Assert.Single(txns);
        Assert.Equal(MaterialTransactionType.Reservation, txns[0].TransactionType);
        Assert.Equal(0m, txns[0].QuantityDelta);
        var itemAfter = await db.InventoryItems.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        Assert.Equal(InventoryItemStatus.Reserved, itemAfter.Status);
    }

    [Fact]
    public async Task CreateReservationAsync_MultipleExpectedDrops_PersistsEachEstimateInSequence()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var request = RequestFor(item.InventoryItemId) with
        {
            ExpectedRemnants =
            [
                new ExpectedRemnantRequest(10m, 15m, ExpectedRemainderSource.Manual),
                new ExpectedRemnantRequest(8m, 20m, ExpectedRemainderSource.Manual)
            ]
        };

        var result = await service.CreateReservationAsync(Guid.NewGuid(), request, userId);

        var reservation = await db.MaterialReservations
            .Include(x => x.ExpectedRemnants)
            .SingleAsync(x => x.MaterialReservationId == result.Result.MaterialReservationId);
        Assert.Collection(reservation.ExpectedRemnants.OrderBy(x => x.Sequence),
            remainder => { Assert.Equal(1, remainder.Sequence); Assert.Equal(10m, remainder.WidthIn); Assert.Equal(15m, remainder.LengthIn); },
            remainder => { Assert.Equal(2, remainder.Sequence); Assert.Equal(8m, remainder.WidthIn); Assert.Equal(20m, remainder.LengthIn); });
        Assert.Equal(10m, reservation.ExpectedRemainderWidthIn);
        Assert.Equal(15m, reservation.ExpectedRemainderLengthIn);
    }

    [Fact]
    public async Task CreateReservationBatchAsync_MoreHoldsThanFreeSheets_CountsUnapprovedHoldsAndHoldsNothing()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var bundle = NewBundle(slotId, specId, userId, 3m);
        var drop = NewDrop(slotId, specId, userId);
        db.InventoryItems.AddRange(bundle, drop);
        await db.SaveChangesAsync();
        await ProposeAsync(db, bundle.InventoryItemId, userId);
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var one = RequestFor(bundle.InventoryItemId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateReservationBatchAsync(Guid.NewGuid(), [RequestFor(drop.InventoryItemId), one, one, one], userId));

        Assert.False(db.ChangeTracker.HasChanges());
        Assert.False(await db.MaterialReservations.AnyAsync(x => x.InventoryItemId == drop.InventoryItemId));
        var held = await service.CreateReservationBatchAsync(Guid.NewGuid(), [one, one], userId);
        Assert.All(held, x => Assert.Equal(ReservationStatus.Approved, x.Status));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateReservationAsync(Guid.NewGuid(), one, userId));
    }

    [Fact]
    public async Task CreateReservationAsync_QuarantinedItem_Throws()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId, InventoryItemStatus.Quarantined);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateReservationAsync(Guid.NewGuid(), RequestFor(item.InventoryItemId), userId));
    }

    [Fact]
    public async Task CreateReservationAsync_StaleObservation_Throws()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewBundle(slotId, specId, userId, 5m, DateTime.UtcNow.AddDays(-91));
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateReservationAsync(Guid.NewGuid(), RequestFor(item.InventoryItemId), userId));
    }

    [Fact]
    public async Task CreateReservationAsync_RetryWithSameCorrelationId_DoesNotDuplicate()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var correlationId = Guid.NewGuid();

        var first = await service.CreateReservationAsync(correlationId, RequestFor(item.InventoryItemId), userId);
        var second = await service.CreateReservationAsync(correlationId, RequestFor(item.InventoryItemId), userId);

        Assert.False(first.WasReplayed);
        Assert.True(second.WasReplayed);
        Assert.Equal(first.Result.MaterialReservationId, second.Result.MaterialReservationId);
        var count = await db.MaterialReservations.CountAsync(x => x.InventoryItemId == item.InventoryItemId);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task CreateReservationAsync_RetryWithSameCorrelationId_DifferentRequest_ThrowsConflict()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var correlationId = Guid.NewGuid();

        await service.CreateReservationAsync(correlationId, RequestFor(item.InventoryItemId), userId);

        await Assert.ThrowsAsync<OperationConflictException>(() => service.CreateReservationAsync(
            correlationId, RequestFor(item.InventoryItemId) with { ShopOpsJobId = "JOB-2" }, userId));
    }

    [Fact]
    public async Task CreateReservationAsync_RetryWithSameCorrelationId_ByDifferentUser_ThrowsOwnershipExceptionWithoutReplaying()
    {
        await using var db = _fixture.CreateContext();
        var (ownerId, slotId, specId) = await SeedAsync(db);
        var otherUser = new AppUser { Username = $"t_{Guid.NewGuid():N}", DisplayName = "Other", Role = AppUserRole.Manager, IsActive = true, PasswordHash = "x" };
        var item = NewDrop(slotId, specId, ownerId);
        db.AddRange(otherUser, item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var correlationId = Guid.NewGuid();
        var request = RequestFor(item.InventoryItemId);

        await service.CreateReservationAsync(correlationId, request, ownerId);

        await Assert.ThrowsAsync<OperationOwnershipException>(() =>
            service.CreateReservationAsync(correlationId, request, otherUser.AppUserId));
        Assert.Equal(1, await db.MaterialReservations.CountAsync(x => x.InventoryItemId == item.InventoryItemId));
    }

    [Fact]
    public async Task CreateReservationBatchAsync_WhenOneItemCannotBeHeld_CreatesNoPartialHolds()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var available = NewDrop(slotId, specId, userId);
        var unavailable = NewDrop(slotId, specId, userId, InventoryItemStatus.Quarantined);
        db.InventoryItems.AddRange(available, unavailable);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateReservationBatchAsync(
            Guid.NewGuid(), [RequestFor(available.InventoryItemId), RequestFor(unavailable.InventoryItemId)], userId));

        // The class shares one database, so count only what this batch could have written.
        var availableId = available.InventoryItemId;
        var unavailableId = unavailable.InventoryItemId;
        Assert.Equal(0, await db.MaterialReservations.CountAsync(x => x.InventoryItemId == availableId || x.InventoryItemId == unavailableId));
        Assert.Equal(0, await db.MaterialTransactions.CountAsync(x => x.InventoryItemId == availableId || x.InventoryItemId == unavailableId));
    }

    [Fact]
    public async Task CreateReservationAsync_OpenNestNest_PersistsNestIdAndName()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var nestId = Guid.NewGuid();

        var result = await service.CreateReservationAsync(Guid.NewGuid(), OpenNestRequestFor(item.InventoryItemId, nestId, "NEST-ON-1"), userId);

        db.ChangeTracker.Clear();
        var reservation = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == result.Result.MaterialReservationId);
        Assert.Equal(nestId, reservation.OpenNestNestId);
        Assert.Equal("NEST-ON-1", reservation.NestName);
    }

    [Fact]
    public async Task CreateReservationBatchAsync_NestPlan_CopiesEachPlateExpectedRemnantAsOpenNest()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var withDrop = NewDrop(slotId, specId, userId);
        var withoutDrop = NewDrop(slotId, specId, userId);
        db.InventoryItems.AddRange(withDrop, withoutDrop);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var nestId = Guid.NewGuid();
        var remnant = new OpenNestExpectedRemnant { Width = 4.5m, Length = 24m, Source = "cutoff" };

        var results = await service.CreateReservationBatchAsync(Guid.NewGuid(), NestHoldPlanner.BuildHoldRequests(nestId, "NEST-ON-3",
        [
            PlannedHold(withDrop.InventoryItemId, new NestSheetSlot(12, 24, 0, null, remnant)),
            PlannedHold(withoutDrop.InventoryItemId, new NestSheetSlot(12, 24, 1, null, null)),
        ]), userId);

        db.ChangeTracker.Clear();
        var reservations = await db.MaterialReservations.Include(x => x.ExpectedRemnants)
            .Where(x => x.OpenNestNestId == nestId).ToDictionaryAsync(x => x.InventoryItemId);
        Assert.Equal(2, results.Count);
        var held = reservations[withDrop.InventoryItemId];
        var drop = Assert.Single(held.ExpectedRemnants);
        Assert.Equal((4.5m, 24m, ExpectedRemainderSource.OpenNest), (drop.WidthIn, drop.LengthIn, drop.SourceType));
        Assert.Equal((4.5m, 24m, ExpectedRemainderSource.OpenNest), (held.ExpectedRemainderWidthIn!.Value, held.ExpectedRemainderLengthIn!.Value, held.ExpectedRemainderSourceType!.Value));
        Assert.Empty(reservations[withoutDrop.InventoryItemId].ExpectedRemnants);
    }

    [Fact]
    public async Task CreateReservationBatchAsync_NestPlanWithAnUnholdableSheet_CreatesNoHoldsOrDrops()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var available = NewDrop(slotId, specId, userId);
        var quarantined = NewDrop(slotId, specId, userId, InventoryItemStatus.Quarantined);
        db.InventoryItems.AddRange(available, quarantined);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var nestId = Guid.NewGuid();
        var remnant = new OpenNestExpectedRemnant { Width = 4.5m, Length = 24m, Source = "cutoff" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateReservationBatchAsync(Guid.NewGuid(),
            NestHoldPlanner.BuildHoldRequests(nestId, "NEST-ON-4",
            [
                PlannedHold(available.InventoryItemId, new NestSheetSlot(12, 24, 0, null, remnant)),
                PlannedHold(quarantined.InventoryItemId, new NestSheetSlot(12, 24, 0, null, remnant)),
            ]), userId));

        Assert.False(await db.MaterialReservations.AnyAsync(x => x.OpenNestNestId == nestId));
        Assert.False(await db.MaterialReservations.AnyAsync(x => x.InventoryItemId == available.InventoryItemId));
    }

    private static NestPlannedHold PlannedHold(long itemId, NestSheetSlot sheet) =>
        new(sheet, itemId, "ITEM", "SLOT", sheet.WidthIn, sheet.LengthIn, "A36 1/4in", 0, null, false);

    [Fact]
    public async Task CreateReservationBatchAsync_OpenNestNest_PersistsNestIdAndNameOnEveryHold()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var first = NewDrop(slotId, specId, userId);
        var second = NewDrop(slotId, specId, userId);
        db.InventoryItems.AddRange(first, second);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var nestId = Guid.NewGuid();

        var results = await service.CreateReservationBatchAsync(Guid.NewGuid(),
            [OpenNestRequestFor(first.InventoryItemId, nestId, "NEST-ON-2"), OpenNestRequestFor(second.InventoryItemId, nestId, "NEST-ON-2")], userId);

        db.ChangeTracker.Clear();
        var ids = results.Select(x => x.MaterialReservationId).ToList();
        var reservations = await db.MaterialReservations.Where(x => ids.Contains(x.MaterialReservationId)).ToListAsync();
        Assert.Equal(2, reservations.Count);
        Assert.All(reservations, reservation =>
        {
            Assert.Equal(nestId, reservation.OpenNestNestId);
            Assert.Equal("NEST-ON-2", reservation.NestName);
        });
    }

    [Fact]
    public async Task ApproveReservationAsync_DropAvailable_SetsApprovedAndReservesItem()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var created = await ProposeAsync(db, item.InventoryItemId, userId);
        var reservation = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == created.Result.MaterialReservationId);

        var result = await service.ApproveReservationAsync(Guid.NewGuid(), reservation.MaterialReservationId, reservation.RowVersion, userId);

        Assert.Equal(ReservationStatus.Approved, result.Status);
        var itemAfter = await db.InventoryItems.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        Assert.Equal(InventoryItemStatus.Reserved, itemAfter.Status);
    }

    [Fact]
    public async Task ApproveReservationAsync_SecondApprovalForSameDrop_FailsTransactionally()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var first = await ProposeAsync(db, item.InventoryItemId, userId);
        var second = await ProposeAsync(db, item.InventoryItemId, userId);
        var firstReservation = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == first.Result.MaterialReservationId);
        var secondReservation = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == second.Result.MaterialReservationId);

        await service.ApproveReservationAsync(Guid.NewGuid(), firstReservation.MaterialReservationId, firstReservation.RowVersion, userId);

        await Assert.ThrowsAsync<ReservationBalanceException>(() =>
            service.ApproveReservationAsync(Guid.NewGuid(), secondReservation.MaterialReservationId, secondReservation.RowVersion, userId));
        var reservationRows = await db.MaterialReservations.Where(x => x.InventoryItemId == item.InventoryItemId).ToListAsync();
        Assert.Single(reservationRows, x => x.Status == ReservationStatus.Approved);
        Assert.Single(reservationRows, x => x.Status == ReservationStatus.Proposed);
    }

    [Fact]
    public async Task ApproveReservationAsync_BundleExceedingOnHand_Throws()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewBundle(slotId, specId, userId, 1m);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var first = await ProposeAsync(db, item.InventoryItemId, userId);
        var second = await ProposeAsync(db, item.InventoryItemId, userId);
        var firstReservation = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == first.Result.MaterialReservationId);
        var secondReservation = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == second.Result.MaterialReservationId);
        await service.ApproveReservationAsync(Guid.NewGuid(), firstReservation.MaterialReservationId, firstReservation.RowVersion, userId);

        await Assert.ThrowsAsync<ReservationBalanceException>(() =>
            service.ApproveReservationAsync(Guid.NewGuid(), secondReservation.MaterialReservationId, secondReservation.RowVersion, userId));
    }

    [Fact]
    public async Task ApproveReservationAsync_BundleQuarantinedAfterProposal_Throws()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewBundle(slotId, specId, userId, 5m);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var created = await ProposeAsync(db, item.InventoryItemId, userId);
        var reservation = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == created.Result.MaterialReservationId);

        // Simulate a quarantine event happening after the reservation was proposed but before approval.
        var itemToQuarantine = await db.InventoryItems.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        itemToQuarantine.Status = InventoryItemStatus.Quarantined;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<ReservationBalanceException>(() =>
            service.ApproveReservationAsync(Guid.NewGuid(), reservation.MaterialReservationId, reservation.RowVersion, userId));
    }

    [Fact]
    public async Task ApproveReservationAsync_GenuineConcurrentApprovalsAtCapacity_ExactlyOneSucceeds()
    {
        // Seed a bundle at exactly QuantityOnHand = 1, with two Proposed reservations against it,
        // then approve both concurrently from two independent DbContexts/transactions to prove the
        // Serializable isolation guard actually prevents double-approval under real overlap —
        // not just sequential calls sharing one DbContext.
        await using var seedDb = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(seedDb);
        var item = NewBundle(slotId, specId, userId, 1m);
        seedDb.InventoryItems.Add(item);
        await seedDb.SaveChangesAsync();
        var seedService = new ReservationService(seedDb, new OperationLogGuard(seedDb), freshnessThresholdDays: 90);
        var first = await ProposeAsync(seedDb, item.InventoryItemId, userId);
        var second = await ProposeAsync(seedDb, item.InventoryItemId, userId);
        var firstReservation = await seedDb.MaterialReservations.SingleAsync(x => x.MaterialReservationId == first.Result.MaterialReservationId);
        var secondReservation = await seedDb.MaterialReservations.SingleAsync(x => x.MaterialReservationId == second.Result.MaterialReservationId);

        await using var db1 = _fixture.CreateContext();
        await using var db2 = _fixture.CreateContext();
        var service1 = new ReservationService(db1, new OperationLogGuard(db1), freshnessThresholdDays: 90);
        var service2 = new ReservationService(db2, new OperationLogGuard(db2), freshnessThresholdDays: 90);

        var task1 = service1.ApproveReservationAsync(Guid.NewGuid(), firstReservation.MaterialReservationId, firstReservation.RowVersion, userId);
        var task2 = service2.ApproveReservationAsync(Guid.NewGuid(), secondReservation.MaterialReservationId, secondReservation.RowVersion, userId);

        Exception? ex1 = null, ex2 = null;
        try { await task1; } catch (Exception ex) { ex1 = ex; }
        try { await task2; } catch (Exception ex) { ex2 = ex; }

        var failures = new[] { ex1, ex2 }.Where(e => e is not null).ToList();
        var successCount = 2 - failures.Count;

        // The point of this test is that the system doesn't corrupt data or hang — exactly one
        // approval must win. Which exception the loser gets depends on SQL Server's lock timing:
        // a clean balance rejection, a DbUpdateException/SqlException wrapping a deadlock or
        // serialization failure, or EF Core's own InvalidOperationException wrapper around a
        // transient SqlException (its "transient failure... consider EnableRetryOnFailure" message,
        // thrown from transaction commit when no retrying execution strategy is configured). All of
        // these mean the same thing here: the database rejected the losing concurrent transaction.
        Assert.Equal(1, successCount);
        Assert.Single(failures);
        var failure = failures[0]!;
        var isAcceptableConcurrencyFailure =
            failure is ReservationBalanceException or DbUpdateException or SqlException
            || failure.InnerException is DbUpdateException or SqlException
            || (failure is InvalidOperationException && failure.Message.Contains("transient failure", StringComparison.OrdinalIgnoreCase));
        Assert.True(isAcceptableConcurrencyFailure,
            $"Expected a balance/concurrency failure, got {failure.GetType().Name}: {failure.Message}" +
            (failure.InnerException is not null ? $" (inner: {failure.InnerException.GetType().Name}: {failure.InnerException.Message})" : ""));

        var itemAfter = await seedDb.InventoryItems.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        var approvedCount = await seedDb.MaterialReservations.CountAsync(x =>
            x.InventoryItemId == item.InventoryItemId && x.Status == ReservationStatus.Approved);
        Assert.Equal(1, approvedCount);
        Assert.Equal(1m, itemAfter.QuantityOnHand); // balance itself is never mutated, only reservation counts
    }

    [Fact]
    public async Task ApproveReservationAsync_StaleRowVersion_ThrowsConcurrencyException()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var created = await ProposeAsync(db, item.InventoryItemId, userId);
        var staleRowVersion = new byte[8];

        await Assert.ThrowsAsync<ReservationConcurrencyException>(() =>
            service.ApproveReservationAsync(Guid.NewGuid(), created.Result.MaterialReservationId, staleRowVersion, userId));
    }

    [Fact]
    public async Task ApproveReservationAsync_AlreadyApproved_ThrowsInvalidOperation()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var created = await ProposeAsync(db, item.InventoryItemId, userId);
        var reservation = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == created.Result.MaterialReservationId);
        await service.ApproveReservationAsync(Guid.NewGuid(), reservation.MaterialReservationId, reservation.RowVersion, userId);
        var approved = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == reservation.MaterialReservationId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApproveReservationAsync(Guid.NewGuid(), approved.MaterialReservationId, approved.RowVersion, userId));
    }

    // Holds are approved when made, so approval tests seed the kind left over from before that.
    private static async Task<(ReservationResult Result, bool WasReplayed)> ProposeAsync(MaterialLedgerDbContext db, long itemId, int userId)
    {
        var request = RequestFor(itemId);
        var hold = new MaterialReservation
        {
            InventoryItemId = itemId, ShopOpsJobId = request.ShopOpsJobId, DrawingId = request.DrawingId, Equipment = request.Equipment,
            ReservedQuantity = 1, Status = ReservationStatus.Proposed, CreatedAtUtc = DateTime.UtcNow, CreatedBy = userId
        };
        db.MaterialReservations.Add(hold);
        await db.SaveChangesAsync();
        db.MaterialTransactions.Add(new MaterialTransaction
        {
            OccurredAtUtc = hold.CreatedAtUtc, RecordedAtUtc = hold.CreatedAtUtc, RecordedBy = userId, InventoryItemId = itemId,
            TransactionType = MaterialTransactionType.Reservation, MaterialReservationId = hold.MaterialReservationId,
            SourceSystem = MaterialTransactionSourceSystem.OperatorUI
        });
        await db.SaveChangesAsync();
        return (new ReservationResult { MaterialReservationId = hold.MaterialReservationId, Status = hold.Status }, false);
    }

    // One Proposed hold per item id, in order; repeat an id to put several holds on the same item.
    private static async Task<List<MaterialReservation>> ProposeHoldsAsync(
        ReservationService service, MaterialLedgerDbContext db, int userId, params long[] itemIds)
    {
        var holds = new List<MaterialReservation>();
        foreach (var itemId in itemIds)
        {
            var created = await ProposeAsync(db, itemId, userId);
            holds.Add(await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == created.Result.MaterialReservationId));
        }
        return holds;
    }

    // Copies the row version: EF replaces the tracked value when the row is next saved.
    private static ApproveReservationRequest ApprovalFor(MaterialReservation hold) =>
        new(hold.MaterialReservationId, hold.RowVersion.ToArray());

    private static async Task<List<MaterialReservation>> ReloadHoldsAsync(MaterialLedgerDbContext db, IEnumerable<MaterialReservation> holds)
    {
        var ids = holds.Select(x => x.MaterialReservationId).ToList();
        db.ChangeTracker.Clear();
        return await db.MaterialReservations.Where(x => ids.Contains(x.MaterialReservationId))
            .OrderBy(x => x.MaterialReservationId).ToListAsync();
    }

    [Fact]
    public async Task ApproveReservationBatchAsync_AllProposed_ApprovesEveryHoldAndReservesSingleSheetItems()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var drop = NewDrop(slotId, specId, userId);
        var sheet = NewDrop(slotId, specId, userId);
        sheet.ItemKind = InventoryItemKind.FullSheet;
        db.InventoryItems.AddRange(drop, sheet);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var holds = await ProposeHoldsAsync(service, db, userId, drop.InventoryItemId, sheet.InventoryItemId);
        // Newest hold first, so request order differs from id order.
        var approvals = new[] { ApprovalFor(holds[1]), ApprovalFor(holds[0]) };

        var results = await service.ApproveReservationBatchAsync(Guid.NewGuid(), approvals, userId);

        Assert.Equal(approvals.Select(x => x.MaterialReservationId), results.Select(x => x.MaterialReservationId));
        Assert.All(results, result => Assert.Equal(ReservationStatus.Approved, result.Status));
        var after = await ReloadHoldsAsync(db, holds);
        Assert.Equal(2, after.Count);
        Assert.All(after, hold =>
        {
            Assert.Equal(ReservationStatus.Approved, hold.Status);
            Assert.Equal(userId, hold.ApprovedBy);
            Assert.NotNull(hold.ApprovedAtUtc);
        });
        Assert.Equal(after[0].ApprovedAtUtc, after[1].ApprovedAtUtc);
        var itemIds = new List<long> { drop.InventoryItemId, sheet.InventoryItemId };
        var itemsAfter = await db.InventoryItems.Where(x => itemIds.Contains(x.InventoryItemId)).ToListAsync();
        Assert.Equal(2, itemsAfter.Count);
        Assert.All(itemsAfter, item => Assert.Equal(InventoryItemStatus.Reserved, item.Status));
    }

    [Fact]
    public async Task ApproveReservationBatchAsync_OneStaleRowVersion_ApprovesNothing()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var first = NewDrop(slotId, specId, userId);
        var second = NewDrop(slotId, specId, userId);
        db.InventoryItems.AddRange(first, second);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var holds = await ProposeHoldsAsync(service, db, userId, first.InventoryItemId, second.InventoryItemId);
        var correlationId = Guid.NewGuid();
        // The stale hold comes last, after the first hold has already passed every check.
        var approvals = new[] { ApprovalFor(holds[0]), new ApproveReservationRequest(holds[1].MaterialReservationId, new byte[8]) };

        await Assert.ThrowsAsync<ReservationConcurrencyException>(() =>
            service.ApproveReservationBatchAsync(correlationId, approvals, userId));

        Assert.False(db.ChangeTracker.HasChanges()); // nothing left pending for a later save on this context
        var after = await ReloadHoldsAsync(db, holds);
        Assert.Equal(2, after.Count);
        Assert.All(after, hold =>
        {
            Assert.Equal(ReservationStatus.Proposed, hold.Status);
            Assert.Null(hold.ApprovedAtUtc);
            Assert.Null(hold.ApprovedBy);
        });
        var itemIds = new List<long> { first.InventoryItemId, second.InventoryItemId };
        var itemsAfter = await db.InventoryItems.Where(x => itemIds.Contains(x.InventoryItemId)).ToListAsync();
        Assert.Equal(2, itemsAfter.Count);
        Assert.All(itemsAfter, item => Assert.Equal(InventoryItemStatus.Available, item.Status));
        Assert.False(await db.OperationLogs.AnyAsync(x => x.CorrelationId == correlationId));
    }

    [Fact]
    public async Task ApproveReservationBatchAsync_HoldNotProposed_ThrowsInvalidOperationAndApprovesNothing()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var first = NewDrop(slotId, specId, userId);
        var second = NewDrop(slotId, specId, userId);
        db.InventoryItems.AddRange(first, second);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var holds = await ProposeHoldsAsync(service, db, userId, first.InventoryItemId, second.InventoryItemId);
        await service.ApproveReservationAsync(Guid.NewGuid(), holds[0].MaterialReservationId, holds[0].RowVersion, userId);
        // Current row versions for both, so only the status check can reject the batch.
        var current = await ReloadHoldsAsync(db, holds);
        var alreadyApproved = current.Single(x => x.MaterialReservationId == holds[0].MaterialReservationId);
        var stillProposed = current.Single(x => x.MaterialReservationId == holds[1].MaterialReservationId);
        Assert.Equal(ReservationStatus.Approved, alreadyApproved.Status);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApproveReservationBatchAsync(
            Guid.NewGuid(), [ApprovalFor(stillProposed), ApprovalFor(alreadyApproved)], userId));

        // EF also reports its own failures as InvalidOperationException, so pin this one to the status check.
        Assert.Contains($"Reservation {alreadyApproved.MaterialReservationId} is Approved", exception.Message);
        Assert.False(db.ChangeTracker.HasChanges());
        var after = await ReloadHoldsAsync(db, [stillProposed]);
        Assert.Equal(ReservationStatus.Proposed, Assert.Single(after).Status);
        var secondAfter = await db.InventoryItems.SingleAsync(x => x.InventoryItemId == second.InventoryItemId);
        Assert.Equal(InventoryItemStatus.Available, secondAfter.Status);
    }

    [Fact]
    public async Task ApproveReservationBatchAsync_SameDropOnTwoHolds_ThrowsBalanceExceptionAndApprovesNothing()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var holds = await ProposeHoldsAsync(service, db, userId, item.InventoryItemId, item.InventoryItemId);

        var exception = await Assert.ThrowsAsync<ReservationBalanceException>(() =>
            service.ApproveReservationBatchAsync(Guid.NewGuid(), holds.Select(ApprovalFor).ToList(), userId));

        Assert.Contains(item.PublicItemCode, exception.Message);
        Assert.False(db.ChangeTracker.HasChanges());
        var after = await ReloadHoldsAsync(db, holds);
        Assert.Equal(2, after.Count);
        Assert.All(after, hold => Assert.Equal(ReservationStatus.Proposed, hold.Status));
        var itemAfter = await db.InventoryItems.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        Assert.Equal(InventoryItemStatus.Available, itemAfter.Status);
    }

    [Fact]
    public async Task ApproveReservationBatchAsync_BundleWithTwoOnHand_ApprovesTwoHoldsInOneBatch()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewBundle(slotId, specId, userId, 2m);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var holds = await ProposeHoldsAsync(service, db, userId, item.InventoryItemId, item.InventoryItemId);

        var results = await service.ApproveReservationBatchAsync(Guid.NewGuid(), holds.Select(ApprovalFor).ToList(), userId);

        Assert.Equal(2, results.Count);
        var after = await ReloadHoldsAsync(db, holds);
        Assert.Equal(2, after.Count);
        Assert.All(after, hold => Assert.Equal(ReservationStatus.Approved, hold.Status));
        var itemAfter = await db.InventoryItems.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        Assert.Equal(InventoryItemStatus.Available, itemAfter.Status); // a bundle is never flipped to Reserved
        Assert.Equal(2m, itemAfter.QuantityOnHand);
    }

    [Fact]
    public async Task ApproveReservationBatchAsync_BundleWithTwoOnHand_RejectsThreeHoldsAndApprovesNothing()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewBundle(slotId, specId, userId, 2m);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var holds = await ProposeHoldsAsync(service, db, userId, item.InventoryItemId, item.InventoryItemId, item.InventoryItemId);

        var exception = await Assert.ThrowsAsync<ReservationBalanceException>(() =>
            service.ApproveReservationBatchAsync(Guid.NewGuid(), holds.Select(ApprovalFor).ToList(), userId));

        Assert.Contains(item.PublicItemCode, exception.Message);
        Assert.False(db.ChangeTracker.HasChanges());
        var after = await ReloadHoldsAsync(db, holds);
        Assert.Equal(3, after.Count);
        Assert.All(after, hold => Assert.Equal(ReservationStatus.Proposed, hold.Status));
    }

    [Fact]
    public async Task ApproveReservationBatchAsync_BundleWithAnActiveHold_CountsItAlongsideTheBatch()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewBundle(slotId, specId, userId, 2m);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var holds = await ProposeHoldsAsync(service, db, userId, item.InventoryItemId, item.InventoryItemId, item.InventoryItemId);
        await service.ApproveReservationAsync(Guid.NewGuid(), holds[0].MaterialReservationId, holds[0].RowVersion, userId);
        var remaining = holds.Skip(1).ToList();

        // One sheet is already spoken for, so only one of the two remaining holds fits.
        await Assert.ThrowsAsync<ReservationBalanceException>(() =>
            service.ApproveReservationBatchAsync(Guid.NewGuid(), remaining.Select(ApprovalFor).ToList(), userId));

        var after = await ReloadHoldsAsync(db, remaining);
        Assert.Equal(2, after.Count);
        Assert.All(after, hold => Assert.Equal(ReservationStatus.Proposed, hold.Status));
    }

    [Fact]
    public async Task ApproveReservationBatchAsync_RetryWithSameCorrelationId_ReturnsSameResultWithoutReapplying()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var first = NewDrop(slotId, specId, userId);
        var second = NewDrop(slotId, specId, userId);
        db.InventoryItems.AddRange(first, second);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var holds = await ProposeHoldsAsync(service, db, userId, first.InventoryItemId, second.InventoryItemId);
        var approvals = holds.Select(ApprovalFor).ToList();
        var correlationId = Guid.NewGuid();

        var firstResults = await service.ApproveReservationBatchAsync(correlationId, approvals, userId);
        var afterFirst = await ReloadHoldsAsync(db, holds);
        // The row versions in the request are now stale, so only a replay can succeed.
        var secondResults = await service.ApproveReservationBatchAsync(correlationId, approvals, userId);

        Assert.Equal(
            firstResults.Select(x => (x.MaterialReservationId, x.Status)),
            secondResults.Select(x => (x.MaterialReservationId, x.Status)));
        var afterSecond = await ReloadHoldsAsync(db, holds);
        Assert.Equal(2, afterSecond.Count);
        for (var i = 0; i < afterSecond.Count; i++)
        {
            Assert.Equal(ReservationStatus.Approved, afterSecond[i].Status);
            Assert.Equal(afterFirst[i].ApprovedAtUtc, afterSecond[i].ApprovedAtUtc);
            Assert.Equal(afterFirst[i].RowVersion, afterSecond[i].RowVersion); // the row was not written again
        }
        Assert.Equal(1, await db.OperationLogs.CountAsync(x => x.CorrelationId == correlationId));
    }

    [Fact]
    public async Task ReleaseReservationAsync_Approved_RestoresItemAvailabilityAndWritesTransaction()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var created = await ProposeAsync(db, item.InventoryItemId, userId);
        var proposed = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == created.Result.MaterialReservationId);
        await service.ApproveReservationAsync(Guid.NewGuid(), proposed.MaterialReservationId, proposed.RowVersion, userId);
        var approved = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == created.Result.MaterialReservationId);

        var result = await service.ReleaseReservationAsync(Guid.NewGuid(), approved.MaterialReservationId, approved.RowVersion, userId, "no longer needed");

        Assert.Equal(ReservationStatus.Released, result.Status);
        var itemAfter = await db.InventoryItems.SingleAsync(x => x.InventoryItemId == item.InventoryItemId);
        Assert.Equal(InventoryItemStatus.Available, itemAfter.Status);
        var releaseTxns = await db.MaterialTransactions.Where(x =>
            x.MaterialReservationId == approved.MaterialReservationId && x.TransactionType == MaterialTransactionType.ReservationRelease).ToListAsync();
        Assert.Single(releaseTxns);
    }

    [Fact]
    public async Task ReleaseReservationAsync_AwaitingCloseout_ThrowsInvalidOperation()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var created = await ProposeAsync(db, item.InventoryItemId, userId);
        var proposed = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == created.Result.MaterialReservationId);
        await service.ApproveReservationAsync(Guid.NewGuid(), proposed.MaterialReservationId, proposed.RowVersion, userId);
        var reservation = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == created.Result.MaterialReservationId);
        reservation.Status = ReservationStatus.AwaitingCloseout;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReleaseReservationAsync(Guid.NewGuid(), reservation.MaterialReservationId, reservation.RowVersion, userId, null));
    }

    [Fact]
    public async Task ReleaseReservationAsync_StaleRowVersion_ThrowsConcurrencyException()
    {
        await using var db = _fixture.CreateContext();
        var (userId, slotId, specId) = await SeedAsync(db);
        var item = NewDrop(slotId, specId, userId);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var created = await service.CreateReservationAsync(Guid.NewGuid(), RequestFor(item.InventoryItemId), userId);
        var staleRowVersion = new byte[8];

        await Assert.ThrowsAsync<ReservationConcurrencyException>(() =>
            service.ReleaseReservationAsync(Guid.NewGuid(), created.Result.MaterialReservationId, staleRowVersion, userId, null));
    }
}

public class ReservationNestReferenceValidationTests
{
    private const string TooLongName = "<201 characters>";

    [Theory]
    [InlineData(true, null, "nest name is required")]
    [InlineData(true, "   ", "nest name is required")]
    [InlineData(true, TooLongName, "200 characters")]
    public async Task CreateReservationAsync_InvalidNestReference_ThrowsBeforeAnyWrite(
        bool hasNestId, string? nestName, string expectedMessage)
    {
        await using var db = CreateDb();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var request = Request(hasNestId, nestName);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateReservationAsync(Guid.NewGuid(), request, 1));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await db.MaterialReservations.CountAsync());
    }

    [Theory]
    [InlineData(true, null, "nest name is required")]
    [InlineData(true, TooLongName, "200 characters")]
    public async Task CreateReservationBatchAsync_InvalidNestReference_ThrowsBeforeAnyWrite(
        bool hasNestId, string? nestName, string expectedMessage)
    {
        await using var db = CreateDb();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var request = Request(hasNestId, nestName);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateReservationBatchAsync(Guid.NewGuid(), [request], 1));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await db.MaterialReservations.CountAsync());
    }

    private static CreateReservationRequest Request(bool hasNestId, string? nestName) =>
        new(1, null, null, null, ReservationEquipment.Laser, null, null, null, null,
            OpenNestNestId: hasNestId ? Guid.NewGuid() : null,
            NestName: nestName == TooLongName ? new string('N', 201) : nestName);

    private static MaterialLedgerDbContext CreateDb() => new(new DbContextOptionsBuilder<MaterialLedgerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
}

// These inputs are rejected before the transaction opens, so no SQL Server database is needed.
// The message is asserted because the in-memory provider would itself throw InvalidOperationException
// if the call got as far as opening a transaction.
public class ReservationApproveBatchValidationTests
{
    [Fact]
    public async Task ApproveReservationBatchAsync_NoHolds_ThrowsBeforeAnyWrite()
    {
        await using var db = CreateDb();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApproveReservationBatchAsync(Guid.NewGuid(), [], 1));

        Assert.Contains("at least one material hold", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await db.OperationLogs.CountAsync());
    }

    [Fact]
    public async Task ApproveReservationBatchAsync_DuplicateReservationIds_ThrowsBeforeAnyWrite()
    {
        await using var db = CreateDb();
        var service = new ReservationService(db, new OperationLogGuard(db), freshnessThresholdDays: 90);
        var approvals = new[]
        {
            new ApproveReservationRequest(41, [1]),
            new ApproveReservationRequest(42, [2]),
            new ApproveReservationRequest(41, [1]),
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApproveReservationBatchAsync(Guid.NewGuid(), approvals, 1));

        Assert.Contains("Reservation 41 is listed more than once", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await db.OperationLogs.CountAsync());
    }

    private static MaterialLedgerDbContext CreateDb() => new(new DbContextOptionsBuilder<MaterialLedgerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
}
