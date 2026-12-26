using MaterialLedger.Data;
using MaterialLedger.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Receiving;

[Authorize(Policy = MaterialLedgerPolicies.RequireProgrammerOrManager)]
public class SuccessModel(MaterialLedgerDbContext db) : PageModel
{
    [BindProperty(SupportsGet = true)] public string Code { get; set; } = string.Empty;
    [BindProperty(SupportsGet = true)] public long? LocationId { get; set; }
    [BindProperty(SupportsGet = true)] public long? PurchaseOrderId { get; set; }

    public string? LocationCode { get; set; }
    public string? PurchaseOrderNumber { get; set; }

    public async Task OnGetAsync()
    {
        LocationCode = await db.InventoryLocations.Where(x => x.InventoryLocationId == LocationId).Select(x => x.LocationCode).SingleOrDefaultAsync();
        PurchaseOrderNumber = await db.PurchaseOrders.Where(x => x.PurchaseOrderId == PurchaseOrderId).Select(x => x.PurchaseOrderNumber).SingleOrDefaultAsync();
    }
}
