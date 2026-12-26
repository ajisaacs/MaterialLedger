using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Closeout;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Authorization;
using MaterialLedger.Web.Pages.Closeout;
using MaterialLedger.Web.Pages.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Inventory;

/// <summary>Records a sheet that was cut without a hold, in one form. Same roles as recording a cut result.</summary>
[Authorize(Policy = MaterialLedgerPolicies.RequireOperatorOrManager)]
public class UseModel(MaterialLedgerDbContext db, InventoryQueryService inventoryQuery, DirectUseService directUse, ILogger<UseModel> logger) : PageModel
{
    public const int MaxDropSizeIn = 1000;

    [BindProperty] public Guid CorrelationId { get; set; }
    [BindProperty] public string ExpectedRowVersionBase64 { get; set; } = string.Empty;
    [BindProperty] public int Quantity { get; set; } = 1;
    [BindProperty] public ProductionConsumptionOutcome? Outcome { get; set; }
    [BindProperty] public List<CloseoutRemnantInput> Drops { get; set; } = [new()];
    [BindProperty] public string? WorkReference { get; set; }
    [BindProperty] public ReservationEquipment? Equipment { get; set; }
    [BindProperty] public string? Notes { get; set; }

    public InventoryItemSummary? Item { get; private set; }
    public IReadOnlyList<InventoryLocation> DropSlots { get; private set; } = [];
    public string? Error { get; private set; }

    public static bool CanUse(InventoryItemSummary item) =>
        item.AvailableQuantity > 0 && item.Status == InventoryItemStatus.Available;

    public async Task<IActionResult> OnGetAsync(long id)
    {
        if (!await LoadAsync(id)) return NotFound();
        if (!CanUse(Item!)) return RedirectToPage("Details", new { id });
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(long id)
    {
        try
        {
            if (!ModelState.IsValid)
                throw new InvalidOperationException("Check the numbers you entered and try again.");
            if (Outcome is not (ProductionConsumptionOutcome.AllConsumed or ProductionConsumptionOutcome.UsableDropCreated))
                throw new InvalidOperationException("Choose what is left after the cut.");

            var drops = Outcome == ProductionConsumptionOutcome.AllConsumed ? [] : Drops
                .Where(x => x.MeasuredUsableWidthIn is not null || x.MeasuredUsableLengthIn is not null || x.DestinationLocationId is not null)
                .Select(x => new UsableDropRequest(x.MeasuredUsableWidthIn ?? 0, x.MeasuredUsableLengthIn ?? 0, x.DestinationLocationId ?? 0))
                .ToList();
            if (Outcome == ProductionConsumptionOutcome.UsableDropCreated
                && (drops.Count == 0 || drops.Any(x => x.MeasuredUsableWidthIn <= 0 || x.MeasuredUsableLengthIn <= 0 || x.DestinationLocationId <= 0)))
                throw new InvalidOperationException("Enter a width, a length and a slot for each drop.");
            if (drops.Any(x => x.MeasuredUsableWidthIn > MaxDropSizeIn || x.MeasuredUsableLengthIn > MaxDropSizeIn))
                throw new InvalidOperationException($"A drop can be at most {MaxDropSizeIn} in on a side. Check the sizes.");

            var result = await directUse.UseAsync(CorrelationId, new UseStockRequest(
                id, Convert.FromBase64String(ExpectedRowVersionBase64), Quantity, drops, WorkReference, Equipment, Notes),
                int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value));

            TempData["ItemMessage"] = $"Recorded {result.Quantity} sheet{(result.Quantity == 1 ? "" : "s")} used."
                + (result.DropCodes.Count == 0 ? "" : $" Mark the drop{(result.DropCodes.Count == 1 ? "" : "s")}: {string.Join(", ", result.DropCodes)}.");
            return RedirectToPage("Details", new { id });
        }
        catch (Exception ex) when (DirectUseService.DatabaseError(ex) is not null)
        {
            // The use may or may not have been saved. Show the item as it is now rather than a form that could record it twice.
            logger.LogError(ex, "Recording use of inventory item {InventoryItemId} hit a database error", id);
            TempData["ItemWarning"] = "Something went wrong and this may already be recorded. Check the quantity and recent activity here before trying again.";
            return RedirectToPage("Details", new { id });
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException
            or ReservationConcurrencyException or OperationConflictException or DbUpdateException)
        {
            Error = ex is DbUpdateException or FormatException ? "This item was changed by someone else. Check it and try again." : ex.Message;
            // Show the stored row version and a new id; everything typed stays.
            ModelState.Clear();
            return await LoadAsync(id) ? Page() : NotFound();
        }
    }

    private async Task<bool> LoadAsync(long id)
    {
        Item = await inventoryQuery.GetItemSummaryAsync(id);
        if (Item is null) return false;
        CorrelationId = Guid.NewGuid();
        ExpectedRowVersionBase64 = Convert.ToBase64String(
            await db.InventoryItems.Where(x => x.InventoryItemId == id).Select(x => x.RowVersion).SingleAsync());
        DropSlots = await ActiveMaterialSlotQuery.Create(db).ToListAsync();
        if (Drops.Count == 0) Drops = [new()];
        return true;
    }
}
