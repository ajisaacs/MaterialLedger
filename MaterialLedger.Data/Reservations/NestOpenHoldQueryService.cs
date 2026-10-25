using MaterialLedger.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Data.Reservations;

/// <summary>
/// Read-only count of open holds per OpenNest nest, in one grouped query. Open means the hold still
/// ties up material or still needs a cut result: the statuses the workboard counts and the closeout
/// queue lists. Released, closed, cancelled and exception holds are done.
/// </summary>
public sealed class NestOpenHoldQueryService(MaterialLedgerDbContext db)
{
    public static readonly IReadOnlyList<ReservationStatus> OpenStatuses =
    [
        ReservationStatus.Proposed, ReservationStatus.Approved, ReservationStatus.AwaitingCloseout
    ];

    public static bool IsOpen(ReservationStatus status) => OpenStatuses.Contains(status);

    /// <summary>
    /// Open-hold count keyed by <see cref="MaterialReservation.OpenNestNestId"/>, for only
    /// <paramref name="nestIds"/> when given, else for every nest. Nests with no open hold are absent.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, int>> CountByNestAsync(
        IReadOnlyCollection<Guid>? nestIds = null, CancellationToken cancellationToken = default)
    {
        if (nestIds is { Count: 0 }) return new Dictionary<Guid, int>();

        var openStatuses = OpenStatuses.ToArray();
        var holds = db.MaterialReservations.AsNoTracking()
            .Where(r => r.OpenNestNestId != null && openStatuses.Contains(r.Status));
        if (nestIds is not null)
        {
            var ids = nestIds.Distinct().ToArray();
            holds = holds.Where(r => ids.Contains(r.OpenNestNestId!.Value));
        }

        return await holds
            .GroupBy(r => r.OpenNestNestId!.Value)
            .Select(g => new { NestId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.NestId, x => x.Count, cancellationToken);
    }
}
