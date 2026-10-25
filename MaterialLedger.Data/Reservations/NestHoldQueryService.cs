using MaterialLedger.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Data.Reservations;

/// <summary>
/// One hold against a sheet of an OpenNest nest. Width is the short side of the item's usable
/// size; both are 0 when the item has no usable size recorded.
/// </summary>
public sealed record NestHold(
    long MaterialReservationId,
    string ItemCode,
    decimal WidthIn,
    decimal LengthIn,
    ReservationStatus Status,
    string LocationCode,
    DateTime CreatedAtUtc);

/// <summary>
/// Read-only list of the holds MaterialLedger has for an OpenNest nest, in every status, for the
/// OpenNest desktop's hold status. The caller decides which statuses count as open.
/// </summary>
public sealed class NestHoldQueryService(MaterialLedgerDbContext db)
{
    public async Task<IReadOnlyList<NestHold>> GetAsync(Guid openNestNestId, CancellationToken cancellationToken = default)
    {
        var rows = await (
                from reservation in db.MaterialReservations
                join item in db.InventoryItems on reservation.InventoryItemId equals item.InventoryItemId
                join location in db.InventoryLocations on item.InventoryLocationId equals location.InventoryLocationId
                where reservation.OpenNestNestId == openNestNestId
                orderby reservation.CreatedAtUtc, reservation.MaterialReservationId
                select new
                {
                    reservation.MaterialReservationId,
                    item.PublicItemCode,
                    Width = item.UsableWidthIn ?? 0m,
                    Length = item.UsableLengthIn ?? 0m,
                    reservation.Status,
                    location.LocationCode,
                    reservation.CreatedAtUtc,
                })
            .ToListAsync(cancellationToken);

        return rows.Select(r => new NestHold(
                r.MaterialReservationId,
                r.PublicItemCode,
                Math.Min(r.Width, r.Length),
                Math.Max(r.Width, r.Length),
                r.Status,
                r.LocationCode,
                DateTime.SpecifyKind(r.CreatedAtUtc, DateTimeKind.Utc)))
            .ToList();
    }
}
