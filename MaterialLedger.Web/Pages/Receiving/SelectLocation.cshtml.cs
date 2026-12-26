using MaterialLedger.Data;
using MaterialLedger.Data.Models;
using MaterialLedger.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Receiving;

/// <summary>Start of receiving: the open orders. The name and URL are from when this page picked the slot.</summary>
[Authorize(Policy = MaterialLedgerPolicies.RequireProgrammerOrManager)]
public class SelectLocationModel(MaterialLedgerDbContext db) : PageModel
{
    [BindProperty(SupportsGet = true)] public long? PoLineId { get; set; }
    public List<OpenOrderRow> OpenOrders { get; set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        // Older links for one order line came through here to pick a slot; the form now asks for it.
        if (PoLineId is not null) return RedirectToPage("NewReceipt", new { poLineId = PoLineId });

        var orders = await db.PurchaseOrders.AsNoTracking()
            .Include(x => x.Vendor)
            .Include(x => x.Lines).ThenInclude(x => x.MaterialSpec)
            .Where(x => x.Lines.Any(line => (line.Status == PurchaseOrderLineStatus.Open || line.Status == PurchaseOrderLineStatus.PartiallyReceived)
                && line.QuantityOrdered > line.QuantityReceived))
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync();
        OpenOrders = orders.Select(OpenOrderRow.From).ToList();
        return Page();
    }
}

public sealed record OpenOrderRow(long PurchaseOrderId, string PurchaseOrderNumber, string? VendorName, DateOnly? OrderDate, decimal QuantityRemaining, string Materials)
{
    private const int MaterialsShown = 3;

    public static OpenOrderRow From(PurchaseOrder order)
    {
        var open = order.Lines
            .Where(x => x.Status is PurchaseOrderLineStatus.Open or PurchaseOrderLineStatus.PartiallyReceived && x.QuantityOrdered > x.QuantityReceived)
            .OrderBy(x => x.LineNumber).ToList();
        var materials = open.Select(x => x.MaterialSpec?.DisplayName).OfType<string>().Distinct().ToList();
        var more = materials.Count - MaterialsShown;
        return new OpenOrderRow(order.PurchaseOrderId, order.PurchaseOrderNumber, order.Vendor?.Name, order.OrderDate,
            open.Sum(x => x.QuantityOrdered - x.QuantityReceived),
            string.Join(", ", materials.Take(MaterialsShown)) + (more > 0 ? $" and {more} more" : ""));
    }
}
