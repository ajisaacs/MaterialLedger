using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Locations;

[Authorize]
public class DetailsModel(MaterialLedgerDbContext db, InventoryQueryService inventoryQuery, InventoryAdjustmentService adjustments) : PageModel
{
    [BindProperty] public Guid CorrelationId { get; set; }
    [BindProperty] public List<long> StillHereItemIds { get; set; } = [];
    public string? Error { get; set; }
    public InventoryLocation? Rack { get; set; }
    public List<InventoryLocation> Slots { get; set; } = [];
    public ILookup<string, InventoryItemSummary> ItemsBySlotCode { get; set; } = Enumerable.Empty<InventoryItemSummary>().ToLookup(x => x.LocationCode);
    public bool CanConfirmSlots { get; set; }

    public async Task<IActionResult> OnGetAsync(string code) => await LoadAsync(code) ? Page() : NotFound();

    /// <summary>Confirms every ticked item in this rack in one go, for someone standing in front of it.</summary>
    public async Task<IActionResult> OnPostStillHereAsync(string code)
    {
        if (!await LoadAsync(code)) return NotFound();
        try
        {
            var inRack = ItemsBySlotCode.SelectMany(x => x).Select(x => x.InventoryItemId).ToHashSet();
            if (!StillHereItemIds.All(inRack.Contains))
                throw new InvalidOperationException("This rack changed since the page was opened. Check the list and try again.");
            await adjustments.ConfirmStillHereAsync(CorrelationId, StillHereItemIds, int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value));
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationConflictException or DbUpdateException)
        {
            db.ChangeTracker.Clear();
            Error = ex is DbUpdateException ? "An item in this rack was changed by someone else. Check the list and try again." : ex.Message;
            return await LoadAsync(code) ? Page() : NotFound();
        }

        TempData["ItemMessage"] = $"Confirmed {StillHereItemIds.Distinct().Count()} item(s) in this rack.";
        return RedirectToPage(new { code });
    }

    private async Task<bool> LoadAsync(string code)
    {
        Rack = await db.InventoryLocations.FirstOrDefaultAsync(x => x.LocationCode == code);
        if (Rack is null)
            return false;

        Slots = await db.InventoryLocations
            .Where(x => x.ParentInventoryLocationId == Rack.InventoryLocationId && x.IsActive)
            .OrderBy(x => x.SortOrder)
            .ToListAsync();
        var items = await inventoryQuery.GetItemsAtLocationsAsync(Slots.Select(x => x.InventoryLocationId).ToList());
        ItemsBySlotCode = items.ToLookup(x => x.LocationCode);
        CanConfirmSlots = !Rack.CapacityConfirmed && (User.IsInRole("Programmer") || User.IsInRole("Manager"));
        return true;
    }
}
