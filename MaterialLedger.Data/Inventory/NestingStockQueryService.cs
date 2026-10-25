using MaterialLedger.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Data.Inventory;

/// <summary>
/// The stock a nesting program may put parts on. Material is matched exactly (family, grade and
/// finish, with a blank grade or finish meaning the catalog has none) and thickness within
/// <see cref="NestingStockQueryService.ThicknessToleranceIn"/>.
/// </summary>
public sealed record NestingStockQuery(string MaterialFamily, string? Grade, string? Finish, decimal ThicknessIn);

/// <summary>A catalog material that matched the query, whether or not any of it is in stock.</summary>
public sealed record NestingStockSpec(
    long MaterialSpecId,
    string DisplayName,
    decimal ThicknessIn,
    string? GaugeLabel,
    string MaterialFamily,
    string? Grade,
    string? Finish);

/// <summary>One inventory item a nest can use, with how many of it are free to cut.</summary>
public sealed record NestingStockItem(
    string ItemCode,
    long MaterialSpecId,
    InventoryItemKind Kind,
    decimal WidthIn,
    decimal LengthIn,
    int AvailableQuantity,
    ShapeClassification Shape,
    string LocationCode,
    string LocationName,
    string? ParentLocationCode,
    decimal? CostPerUnit,
    DateTime LastObservedAtUtc);

public sealed record NestingStockResult(IReadOnlyList<NestingStockSpec> Specs, IReadOnlyList<NestingStockItem> Items);

/// <summary>
/// Read-only stock lookup for nesting (CutSend, OpenNest). Uses the same availability rules as the
/// inventory search: not quarantined, depleted or scrapped, observed within the freshness
/// threshold, and quantity left after active reservations. Items without a recorded usable
/// size cannot be nested and are left out.
/// </summary>
public sealed class NestingStockQueryService(MaterialLedgerDbContext db, int freshnessThresholdDays)
{
    public const decimal ThicknessToleranceIn = 0.001m;

    private static readonly ReservationStatus[] ActiveReservationStatuses =
    [
        ReservationStatus.Proposed, ReservationStatus.Approved, ReservationStatus.AwaitingCloseout
    ];

    public async Task<NestingStockResult> GetAsync(NestingStockQuery query, CancellationToken cancellationToken = default)
    {
        var specs = await Matching(db.MaterialSpecs, query.MaterialFamily, query.Grade, query.Finish, query.ThicknessIn)
            .OrderBy(s => s.ThicknessIn)
            .Select(SpecProjection)
            .ToListAsync(cancellationToken);
        return new NestingStockResult(specs, await ItemsAsync(specs, cancellationToken));
    }

    /// <summary>
    /// Active catalog materials with exactly this family, grade and finish (a blank grade or finish
    /// meaning the catalog has none) and a thickness within <see cref="ThicknessToleranceIn"/>.
    /// </summary>
    public static IQueryable<MaterialSpec> Matching(IQueryable<MaterialSpec> specs,
        string materialFamily, string? grade, string? finish, decimal thicknessIn)
    {
        var family = materialFamily.Trim();
        var exactGrade = string.IsNullOrWhiteSpace(grade) ? null : grade.Trim();
        var exactFinish = string.IsNullOrWhiteSpace(finish) ? null : finish.Trim();
        var minThickness = thicknessIn - ThicknessToleranceIn;
        var maxThickness = thicknessIn + ThicknessToleranceIn;

        // The database collation is case-insensitive, so == matches "steel" to "Steel".
        return specs.Where(s => s.IsActive
            && s.MaterialFamily == family
            && (exactGrade == null ? s.Grade == null || s.Grade == "" : s.Grade == exactGrade)
            && (exactFinish == null ? s.Finish == null || s.Finish == "" : s.Finish == exactFinish)
            && s.ThicknessIn >= minThickness && s.ThicknessIn <= maxThickness);
    }

    /// <summary>
    /// The stock of catalog materials a caller already resolved (OpenNest's acceptance rules).
    /// Inactive or missing specs are left out; specs come back in <paramref name="materialSpecIds"/> order.
    /// </summary>
    public async Task<NestingStockResult> GetByMaterialSpecIdsAsync(IReadOnlyList<long> materialSpecIds, CancellationToken cancellationToken = default)
    {
        var found = await db.MaterialSpecs
            .Where(s => s.IsActive && materialSpecIds.Contains(s.MaterialSpecId))
            .Select(SpecProjection)
            .ToListAsync(cancellationToken);
        var specs = found.OrderBy(s => IndexOf(materialSpecIds, s.MaterialSpecId)).ToList();
        return new NestingStockResult(specs, await ItemsAsync(specs, cancellationToken));
    }

    private static int IndexOf(IReadOnlyList<long> ids, long id)
    {
        for (var i = 0; i < ids.Count; i++)
            if (ids[i] == id)
                return i;
        return int.MaxValue;
    }

    private static readonly System.Linq.Expressions.Expression<Func<MaterialSpec, NestingStockSpec>> SpecProjection = s =>
        new NestingStockSpec(s.MaterialSpecId, s.DisplayName, s.ThicknessIn, s.GaugeLabel, s.MaterialFamily, s.Grade, s.Finish);

    private async Task<IReadOnlyList<NestingStockItem>> ItemsAsync(IReadOnlyList<NestingStockSpec> specs, CancellationToken cancellationToken)
    {
        if (specs.Count == 0)
            return [];

        var specIds = specs.Select(s => s.MaterialSpecId).ToList();
        var staleBeforeUtc = DateTime.UtcNow.AddDays(-freshnessThresholdDays);
        var rows = await (
                from item in db.InventoryItems
                join location in db.InventoryLocations on item.InventoryLocationId equals location.InventoryLocationId
                join parent in db.InventoryLocations on location.ParentInventoryLocationId equals parent.InventoryLocationId into parents
                from parent in parents.DefaultIfEmpty()
                join lot in db.SheetLots on item.SheetLotId equals lot.SheetLotId into lots
                from lot in lots.DefaultIfEmpty()
                where specIds.Contains(item.MaterialSpecId)
                    && item.Status != InventoryItemStatus.Depleted
                    && item.Status != InventoryItemStatus.Scrapped
                    && item.Status != InventoryItemStatus.Quarantined
                    && item.LastObservedAtUtc >= staleBeforeUtc
                    && item.UsableWidthIn > 0 && item.UsableLengthIn > 0
                let held = db.MaterialReservations.Count(r =>
                    r.InventoryItemId == item.InventoryItemId && ActiveReservationStatuses.Contains(r.Status))
                where item.QuantityOnHand - held >= 1
                orderby location.LocationCode, item.PublicItemCode
                select new
                {
                    item.PublicItemCode,
                    item.MaterialSpecId,
                    item.ItemKind,
                    Width = item.UsableWidthIn!.Value,
                    Length = item.UsableLengthIn!.Value,
                    Available = item.QuantityOnHand - held,
                    item.ShapeClassification,
                    location.LocationCode,
                    LocationName = location.DisplayName,
                    ParentCode = parent == null ? null : parent.LocationCode,
                    Cost = lot == null ? null : lot.CostPerUnit,
                    item.LastObservedAtUtc,
                })
            .ToListAsync(cancellationToken);

        return rows.Select(r => new NestingStockItem(
                r.PublicItemCode,
                r.MaterialSpecId,
                r.ItemKind,
                Math.Min(r.Width, r.Length),
                Math.Max(r.Width, r.Length),
                (int)decimal.Floor(r.Available),
                r.ShapeClassification,
                r.LocationCode,
                r.LocationName,
                r.ParentCode,
                r.Cost,
                r.LastObservedAtUtc))
            .ToList();
    }
}
