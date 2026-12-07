using MaterialLedger.Data;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Closeout;

[Authorize(Policy = MaterialLedgerPolicies.RequireOperatorOrManager)]
public class SuccessModel(MaterialLedgerDbContext db) : PageModel
{
    [BindProperty(SupportsGet = true)] public ReservationStatus? Status { get; set; }
    [BindProperty(SupportsGet = true)] public ReservationEquipment? Equipment { get; set; }
    public long ReservationId { get; set; }
    public string? RemnantCode { get; set; }
    public long? RemnantItemId { get; set; }

    public bool HoldFound { get; set; }
    public string? ItemCode { get; set; }
    public Guid? NestId { get; set; }
    public string? NestName { get; set; }
    /// <summary>Holds of <see cref="NestId"/> that are approved or cut and can take a cut result now; 0 when the hold has no nest.</summary>
    public int CutResultNeededCount { get; set; }
    /// <summary>Holds of <see cref="NestId"/> that are still proposed, so no cut result can be recorded for them yet.</summary>
    public int AwaitingApprovalCount { get; set; }
    /// <summary>Every hold of <see cref="NestId"/> that is still open.</summary>
    public int OpenNestHoldCount => CutResultNeededCount + AwaitingApprovalCount;

    public async Task OnGetAsync(long id, string? remnantCode, long? remnantItemId, CancellationToken cancellationToken = default)
    {
        ReservationId = id;
        RemnantCode = remnantCode;
        RemnantItemId = remnantItemId;

        var hold = await db.MaterialReservations.AsNoTracking()
            .Where(r => r.MaterialReservationId == id)
            .Select(r => new { r.OpenNestNestId, r.NestName, ItemCode = r.InventoryItem!.PublicItemCode })
            .FirstOrDefaultAsync(cancellationToken);
        if (hold is null)
            return;

        HoldFound = true;
        ItemCode = hold.ItemCode;
        if (hold.OpenNestNestId is not { } nestId)
            return;

        NestId = nestId;
        NestName = hold.NestName;
        var openStatuses = NestOpenHoldQueryService.OpenStatuses.ToArray();
        var statuses = await db.MaterialReservations.AsNoTracking()
            .Where(r => r.OpenNestNestId == nestId && openStatuses.Contains(r.Status))
            .Select(r => r.Status)
            .ToListAsync(cancellationToken);
        AwaitingApprovalCount = statuses.Count(status => status == ReservationStatus.Proposed);
        CutResultNeededCount = statuses.Count - AwaitingApprovalCount;
    }
}
