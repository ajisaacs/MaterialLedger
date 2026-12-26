using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Census;
using MaterialLedger.Data.Closeout;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Models;
using MaterialLedger.Web.Authorization;
using MaterialLedger.Web.Pages.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Census;

/// <summary>What the ledger already has in one slot, shown beside the count form.</summary>
public sealed record SlotItems(long LocationId, string LocationCode, IReadOnlyList<InventoryItem> Items);

/// <summary>
/// Counts material that is already on the floor. After each item the form comes back with the same
/// slot and material, so a rack can be counted without choosing them again.
/// </summary>
[Authorize(Policy = MaterialLedgerPolicies.RequireProgrammerOrManager)]
public class NewOpeningBalanceModel(MaterialLedgerDbContext db, OpeningBalanceService openingBalance) : PageModel
{
    [BindProperty] public long? LocationId { get; set; }
    [BindProperty] public Guid CorrelationId { get; set; }
    [BindProperty] public long? ExistingMaterialSpecId { get; set; }
    [BindProperty] public bool IsDrop { get; set; }
    [BindProperty] public decimal Quantity { get; set; } = 1;
    [BindProperty] public decimal? UsableWidthIn { get; set; }
    [BindProperty] public decimal? UsableLengthIn { get; set; }
    [BindProperty] public ShapeClassification ShapeClassification { get; set; } = ShapeClassification.Rectangular;
    [BindProperty] public bool IsQuarantined { get; set; }
    [BindProperty] public string? Notes { get; set; }

    public List<InventoryLocation> Slots { get; private set; } = [];
    public SlotItems? InSlot { get; private set; }
    public List<MaterialSpec> AvailableSpecs { get; private set; } = [];
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(long? locationId, long? materialSpecId, long? copyFromItemId)
    {
        LocationId = locationId;
        ExistingMaterialSpecId = materialSpecId;
        CorrelationId = Guid.NewGuid();
        await LoadAsync();
        if (locationId is not null && InSlot is null) return NotFound();

        if (InSlot?.Items.FirstOrDefault(x => x.InventoryItemId == copyFromItemId) is { } prior)
        {
            ExistingMaterialSpecId = prior.MaterialSpecId;
            IsDrop = prior.ItemKind == InventoryItemKind.Drop;
            UsableWidthIn = prior.UsableWidthIn;
            UsableLengthIn = prior.UsableLengthIn;
            ShapeClassification = prior.ShapeClassification;
        }

        return Page();
    }

    /// <summary>The list for a newly chosen slot, fetched without losing what is typed in the form.</summary>
    public async Task<IActionResult> OnGetSlotItemsAsync(long locationId)
    {
        LocationId = locationId;
        await LoadAsync();
        return InSlot is null ? NotFound() : Partial("_SlotItems", InSlot);
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadAsync();
        try
        {
            if (!ModelState.IsValid)
                throw new ArgumentException("Check the numbers you entered and try again.");
            if (InSlot is null)
                throw new ArgumentException("Choose the slot you are counting.");
            var spec = AvailableSpecs.FirstOrDefault(x => x.MaterialSpecId == ExistingMaterialSpecId)
                ?? throw new ArgumentException("Choose a material and thickness from the catalog.");

            var itemKind = IsDrop ? InventoryItemKind.Drop
                : Quantity > 1 ? InventoryItemKind.FullSheetBundle
                : InventoryItemKind.FullSheet;
            var quantity = IsDrop ? 1m : Quantity;
            var result = await openingBalance.RecordOpeningBalanceAsync(CorrelationId,
                new OpeningBalanceRequest(InSlot.LocationId, spec.MaterialSpecId, itemKind, quantity,
                    UsableWidthIn, UsableLengthIn, ShapeClassification, IsQuarantined, Notes),
                int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value));

            TempData["CountMessage"] = IsDrop
                ? $"Saved in {InSlot.LocationCode}. Mark the drop: {result.PublicItemCode}."
                : $"Saved {result.PublicItemCode} in {InSlot.LocationCode}: {quantity:0} × {spec.DisplayName}.";
            return RedirectToPage(new { locationId = InSlot.LocationId, materialSpecId = spec.MaterialSpecId });
        }
        catch (Exception ex) when (DirectUseService.IsDeadlock(ex))
        {
            Error = DirectUseService.SubmitAgainMessage;
            return Page();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OperationConflictException)
        {
            Error = ex is OperationConflictException
                ? "This may already be saved. Check the list for this slot before adding it again."
                : ex.Message;
            return Page();
        }
    }

    private async Task LoadAsync()
    {
        Slots = await ActiveMaterialSlotQuery.Create(db).AsNoTracking().ToListAsync();
        AvailableSpecs = await db.MaterialSpecs
            .AsNoTracking()
            .Where(x => x.IsActive)
            .OrderBy(x => x.MaterialFamily).ThenBy(x => x.Grade).ThenBy(x => x.Finish).ThenBy(x => x.ThicknessIn)
            .ToListAsync();
        if (Slots.FirstOrDefault(x => x.InventoryLocationId == LocationId) is { } slot)
            InSlot = new SlotItems(slot.InventoryLocationId, slot.LocationCode,
                await openingBalance.GetActiveItemsAtLocationAsync(slot.InventoryLocationId));
    }
}
