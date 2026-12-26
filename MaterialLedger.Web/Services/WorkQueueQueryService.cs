using MaterialLedger.Data;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Shared;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Services;

public sealed record WorkQueueItem(
    long MaterialReservationId,
    long InventoryItemId,
    string PublicItemCode,
    string MaterialDisplayName,
    string LocationCode,
    string WorkReference,
    string Equipment,
    string WorkflowLabel,
    DateTime TimestampUtc,
    Guid? OpenNestNestId,
    bool IsOpenHold);

/// <summary>
/// One cut waiting for its result: every waiting hold of an OpenNest nest together, or a single hold without a nest.
/// <paramref name="MaterialReservationId"/> is the newest hold of the row.
/// </summary>
public sealed record WaitingCut(
    long MaterialReservationId,
    Guid? OpenNestNestId,
    string WorkReference,
    string Material,
    int SheetCount,
    string Locations,
    string? Equipment);

public sealed class WorkQueueSummary
{
    public required int AvailableMaterialCount { get; init; }
    public required int ApprovalNeededCount { get; init; }
    public required int ReadyForCuttingCount { get; init; }
    /// <summary>All cuts waiting for a result, counted like <see cref="WaitingCuts"/>: a nest counts once.</summary>
    public required int CutResultNeededCount { get; init; }
    public required int AttentionNeededCount { get; init; }
    public required IReadOnlyList<WorkQueueItem> RecentWork { get; init; }
    /// <summary>The newest cuts waiting for a result, at most <see cref="WorkQueueQueryService.WaitingCutLimit"/>.</summary>
    public required IReadOnlyList<WaitingCut> WaitingCuts { get; init; }
}

/// <summary>
/// Read-only control-board projection. It does not change reservation, closeout, or inventory state.
/// </summary>
public sealed class WorkQueueQueryService(MaterialLedgerDbContext db, InventoryQueryService inventory)
{
    public const int WaitingCutLimit = 8;
    private const int RecentWorkLimit = 10;
    private const int WaitingCutLocationLimit = 3;
    private const string MaterialUnavailable = "Material specification unavailable";
    private const string LocationUnavailable = "Location unavailable";

    public async Task<WorkQueueSummary> GetAsync()
    {
        var availableMaterialCount = await inventory.CountAsync(new InventoryFilter(
            MaterialFamily: null, Grade: null, Finish: null, ThicknessIn: null, ItemKind: null,
            MinUsableWidthIn: null, MinUsableLengthIn: null, LocationCode: null, AvailableOnly: true));

        // Keep the queue predicates on source entities. EF Core cannot translate
        // predicates over members of a constructed ReservationProjection record.
        // The inner join intentionally excludes corrupt legacy reservations whose inventory row is absent.
        var reservationRows =
            from reservation in db.MaterialReservations.AsNoTracking()
            join item in db.InventoryItems.AsNoTracking() on reservation.InventoryItemId equals item.InventoryItemId
            select new { Reservation = reservation, Item = item };

        var approvalNeededCount = await reservationRows
            .Where(row => row.Reservation.Status == ReservationStatus.Proposed)
            .CountAsync();
        var readyForCuttingCount = await reservationRows
            .Where(row => row.Reservation.Status == ReservationStatus.Approved)
            .CountAsync();

        // Holds of one nest share a group; a hold without a nest is keyed by its own id. Grouping in SQL
        // keeps the limit on groups, so a nest with many sheets cannot push other work off the board.
        var waitingRows = reservationRows
            .Where(row => row.Reservation.Status == ReservationStatus.Approved
                || row.Reservation.Status == ReservationStatus.AwaitingCloseout);
        var waitingGroups = waitingRows
            .GroupBy(row => new
            {
                NestId = row.Reservation.OpenNestNestId,
                HoldId = row.Reservation.OpenNestNestId == null ? row.Reservation.MaterialReservationId : 0L
            })
            .Select(group => new
            {
                group.Key.NestId,
                NewestAtUtc = group.Max(row => row.Reservation.ApprovedAtUtc ?? row.Reservation.CreatedAtUtc),
                NewestHoldId = group.Max(row => row.Reservation.MaterialReservationId)
            });
        var cutResultNeededCount = await waitingGroups.CountAsync();
        var newestGroups = await waitingGroups
            .OrderByDescending(group => group.NewestAtUtc)
            .ThenByDescending(group => group.NewestHoldId)
            .Take(WaitingCutLimit)
            .ToListAsync();
        var waitingNestIds = newestGroups.Where(group => group.NestId != null).Select(group => group.NestId).ToList();
        var waitingHoldIds = newestGroups.Where(group => group.NestId == null).Select(group => group.NewestHoldId).ToList();
        var waitingHolds = newestGroups.Count == 0 ? [] : await (
            from row in waitingRows
            where row.Reservation.OpenNestNestId == null
                ? waitingHoldIds.Contains(row.Reservation.MaterialReservationId)
                : waitingNestIds.Contains(row.Reservation.OpenNestNestId)
            join spec in db.MaterialSpecs.AsNoTracking() on row.Item.MaterialSpecId equals spec.MaterialSpecId into specs
            from spec in specs.DefaultIfEmpty()
            join location in db.InventoryLocations.AsNoTracking() on row.Item.InventoryLocationId equals location.InventoryLocationId into locations
            from location in locations.DefaultIfEmpty()
            select new WaitingHold(
                row.Reservation.MaterialReservationId,
                row.Reservation.OpenNestNestId,
                row.Reservation.ShopOpsJobId,
                row.Reservation.DrawingId,
                row.Reservation.DrawingRevision,
                row.Reservation.NestName,
                row.Reservation.Equipment,
                row.Reservation.ReservedQuantity,
                row.Item.MaterialSpecId,
                spec == null ? null : spec.DisplayName,
                location == null ? null : location.LocationCode))
            .ToListAsync();
        var waitingCuts = newestGroups
            .Select(group => waitingHolds
                .Where(hold => group.NestId is null
                    ? hold.MaterialReservationId == group.NewestHoldId
                    : hold.OpenNestNestId == group.NestId)
                .OrderByDescending(hold => hold.MaterialReservationId)
                .ToList())
            // A cut result recorded between the two queries leaves its group empty.
            .Where(holds => holds.Count > 0)
            .Select(ToWaitingCut)
            .ToList();
        var recentReservationRows = reservationRows
            .OrderByDescending(row => row.Reservation.ApprovedAtUtc ?? row.Reservation.CreatedAtUtc)
            .ThenByDescending(row => row.Reservation.MaterialReservationId)
            .Take(RecentWorkLimit);
        var recentWork = await (
            from row in recentReservationRows
            join spec in db.MaterialSpecs.AsNoTracking() on row.Item.MaterialSpecId equals spec.MaterialSpecId into specs
            from spec in specs.DefaultIfEmpty()
            join location in db.InventoryLocations.AsNoTracking() on row.Item.InventoryLocationId equals location.InventoryLocationId into locations
            from location in locations.DefaultIfEmpty()
            select new ReservationProjection(
                row.Reservation.MaterialReservationId,
                row.Item.InventoryItemId,
                row.Item.PublicItemCode,
                spec == null ? null : spec.DisplayName,
                location == null ? null : location.LocationCode,
                row.Reservation.ShopOpsJobId,
                row.Reservation.DrawingId,
                row.Reservation.DrawingRevision,
                row.Reservation.NestName,
                row.Reservation.OpenNestNestId,
                row.Reservation.Equipment,
                row.Reservation.Status,
                row.Reservation.CreatedAtUtc,
                row.Reservation.ApprovedAtUtc ?? row.Reservation.CreatedAtUtc))
            .ToListAsync();
        var attentionNeededCount = await db.MaterialExceptions.AsNoTracking()
            .Where(exceptionItem => exceptionItem.Status == MaterialExceptionStatus.Open)
            .CountAsync();

        return new WorkQueueSummary
        {
            AvailableMaterialCount = availableMaterialCount,
            ApprovalNeededCount = approvalNeededCount,
            ReadyForCuttingCount = readyForCuttingCount,
            CutResultNeededCount = cutResultNeededCount,
            AttentionNeededCount = attentionNeededCount,
            RecentWork = recentWork.Select(ToWorkQueueItem).ToList(),
            WaitingCuts = waitingCuts
        };
    }

    private static WaitingCut ToWaitingCut(List<WaitingHold> holds)
    {
        var newest = holds[0];
        var materialCount = holds.Select(hold => hold.MaterialSpecId).Distinct().Count();
        var locations = holds.Select(hold => hold.LocationCode ?? LocationUnavailable).Distinct().Order(StringComparer.Ordinal).ToList();
        var equipment = holds.Where(hold => hold.Equipment is not null).Select(hold => hold.Equipment!.Value).Distinct().Order().ToList();
        return new WaitingCut(
            newest.MaterialReservationId,
            newest.OpenNestNestId,
            newest.OpenNestNestId is null
                ? WorkReference(newest.ShopOpsJobId, newest.DrawingId, newest.DrawingRevision, newest.NestName)
                : NestReference(holds),
            materialCount == 1 ? newest.MaterialDisplayName ?? MaterialUnavailable : $"{materialCount} materials",
            holds.Sum(hold => hold.ReservedQuantity),
            locations.Count <= WaitingCutLocationLimit
                ? string.Join(", ", locations)
                : $"{string.Join(", ", locations.Take(WaitingCutLocationLimit))} +{locations.Count - WaitingCutLocationLimit} more",
            equipment.Count == 0 ? null : string.Join(", ", equipment));
    }

    private static string NestReference(List<WaitingHold> holds)
    {
        var name = holds.Select(hold => hold.NestName).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
        return name is null ? "Unnamed nest" : $"Nest {name}";
    }

    private static WorkQueueItem ToWorkQueueItem(ReservationProjection reservation)
    {
        var workflow = ReservationWorkflowDisplay.For(reservation.Status);
        return new WorkQueueItem(
            reservation.MaterialReservationId,
            reservation.InventoryItemId,
            reservation.PublicItemCode,
            reservation.MaterialDisplayName ?? MaterialUnavailable,
            reservation.LocationCode ?? LocationUnavailable,
            WorkReference(reservation.ShopOpsJobId, reservation.DrawingId, reservation.DrawingRevision, reservation.NestName),
            reservation.Equipment?.ToString() ?? "Equipment not assigned",
            workflow.Label,
            reservation.TimestampUtc,
            reservation.OpenNestNestId,
            NestOpenHoldQueryService.IsOpen(reservation.Status));
    }

    private static string WorkReference(string? shopOpsJobId, string? drawingId, string? drawingRevision, string? nestName)
    {
        if (!string.IsNullOrWhiteSpace(shopOpsJobId)) return $"Job {shopOpsJobId}";
        if (!string.IsNullOrWhiteSpace(drawingId)) return string.IsNullOrWhiteSpace(drawingRevision) ? $"Drawing {drawingId}" : $"Drawing {drawingId} rev {drawingRevision}";
        if (!string.IsNullOrWhiteSpace(nestName)) return $"Nest {nestName}";
        return "Unassigned material hold";
    }

    private sealed record ReservationProjection(long MaterialReservationId, long InventoryItemId, string PublicItemCode, string? MaterialDisplayName,
        string? LocationCode, string? ShopOpsJobId, string? DrawingId, string? DrawingRevision,
        string? NestName, Guid? OpenNestNestId, ReservationEquipment? Equipment, ReservationStatus Status, DateTime CreatedAtUtc, DateTime TimestampUtc);

    private sealed record WaitingHold(long MaterialReservationId, Guid? OpenNestNestId, string? ShopOpsJobId, string? DrawingId, string? DrawingRevision,
        string? NestName, ReservationEquipment? Equipment, int ReservedQuantity, long MaterialSpecId, string? MaterialDisplayName, string? LocationCode);

}
