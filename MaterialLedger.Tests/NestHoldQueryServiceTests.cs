using MaterialLedger.Data;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using Xunit;

namespace MaterialLedger.Tests;

[Trait("Category", "Integration")]
public class NestHoldQueryServiceTests : IClassFixture<SqlServerTestDatabaseFixture>
{
    private readonly SqlServerTestDatabaseFixture _fixture;
    public NestHoldQueryServiceTests(SqlServerTestDatabaseFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task GetAsync_ListsEveryStatusForTheNestOldestFirst()
    {
        await using var db = _fixture.CreateContext();
        var user = new AppUser { Username = $"t_{Guid.NewGuid():N}", DisplayName = "T", Role = AppUserRole.Programmer, IsActive = true, PasswordHash = "x" };
        var slot = new InventoryLocation { LocationCode = $"HOLD-{Guid.NewGuid():N}"[..20], DisplayName = "Shelf", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        var spec = new MaterialSpec { MaterialFamily = $"Fam-{Guid.NewGuid():N}"[..30], Grade = "A36", ThicknessIn = .25m, DisplayName = "A36 1/4", IsActive = true };
        db.AddRange(user, slot, spec);
        await db.SaveChangesAsync();
        InventoryItem Item(decimal? width, decimal? length) => new()
        {
            PublicItemCode = $"IT-{Guid.NewGuid():N}"[..20], MaterialSpecId = spec.MaterialSpecId, InventoryLocationId = slot.InventoryLocationId,
            ItemKind = InventoryItemKind.Drop, Status = InventoryItemStatus.Reserved, QuantityOnHand = 1m, UsableWidthIn = width, UsableLengthIn = length,
            ShapeClassification = ShapeClassification.Rectangular, LastObservedAtUtc = DateTime.UtcNow, LastObservedBy = user.AppUserId,
        };
        var drop = Item(52.5m, 30m);
        var unsized = Item(null, null);
        var otherNestItem = Item(48m, 96m);
        db.InventoryItems.AddRange(drop, unsized, otherNestItem);
        await db.SaveChangesAsync();

        var nestId = Guid.NewGuid();
        var created = DateTime.UtcNow.AddHours(-2);
        MaterialReservation Hold(InventoryItem item, Guid nest, ReservationStatus status, DateTime at) => new()
        {
            InventoryItemId = item.InventoryItemId, OpenNestNestId = nest, NestName = "Nest", Status = status,
            ReservedQuantity = 1, CreatedAtUtc = at, CreatedBy = user.AppUserId,
        };
        var later = Hold(unsized, nestId, ReservationStatus.Cancelled, created.AddMinutes(5));
        var earlier = Hold(drop, nestId, ReservationStatus.Released, created);
        db.MaterialReservations.AddRange(later, earlier, Hold(otherNestItem, Guid.NewGuid(), ReservationStatus.Approved, created));
        await db.SaveChangesAsync();
        var service = new NestHoldQueryService(db);

        var holds = await service.GetAsync(nestId);

        Assert.Equal(new[] { earlier.MaterialReservationId, later.MaterialReservationId }, holds.Select(h => h.MaterialReservationId));
        var first = holds[0];
        Assert.Equal((drop.PublicItemCode, 30m, 52.5m, ReservationStatus.Released, slot.LocationCode),
            (first.ItemCode, first.WidthIn, first.LengthIn, first.Status, first.LocationCode));
        Assert.Equal(DateTimeKind.Utc, first.CreatedAtUtc.Kind);
        Assert.Equal((0m, 0m, ReservationStatus.Cancelled), (holds[1].WidthIn, holds[1].LengthIn, holds[1].Status));

        Assert.Empty(await service.GetAsync(Guid.NewGuid()));
    }
}
