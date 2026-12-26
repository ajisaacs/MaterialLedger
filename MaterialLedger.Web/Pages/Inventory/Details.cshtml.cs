using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Web.Pages.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Inventory;

[Authorize]
public class DetailsModel(InventoryQueryService inventoryQuery, InventoryAdjustmentService adjustments, MaterialLedgerDbContext db) : PageModel
{
    [BindProperty] public Guid CorrelationId { get; set; }
    [BindProperty] public string ExpectedRowVersionBase64 { get; set; } = string.Empty;
    [BindProperty] public string? ReturnUrl { get; set; }
    [BindProperty] public long? MoveToLocationId { get; set; }
    [BindProperty] public decimal? Quantity { get; set; }
    [BindProperty] public decimal? UsableWidthIn { get; set; }
    [BindProperty] public decimal? UsableLengthIn { get; set; }
    [BindProperty] public StockRemovalReason? RemovalReason { get; set; }
    [BindProperty] public string? Notes { get; set; }

    public InventoryItemSummary? Item { get; set; }
    public InventoryItemSummary? SourceSheet { get; set; }
    public IReadOnlyList<ReservationSummary> Reservations { get; set; } = [];
    public IReadOnlyList<TransactionSummary> Transactions { get; set; } = [];
    public IReadOnlyList<ExceptionSummary> Exceptions { get; set; } = [];
    public IReadOnlyList<InventoryLocation> MoveChoices { get; set; } = [];
    public bool InStock => Item is { Status: not (InventoryItemStatus.Depleted or InventoryItemStatus.Scrapped) };
    /// <summary>Quantity, size, quarantine and removal. Confirming and moving are open to every role.</summary>
    public bool CanCorrect => User.IsInRole("Programmer") || User.IsInRole("Manager");
    public bool CanRecordUse => User.IsInRole("Operator") || User.IsInRole("Manager");
    public string? Error { get; set; }

    public async Task<IActionResult> OnGetAsync(long id) => await LoadAsync(id) ? Page() : NotFound();

    public Task<IActionResult> OnPostStillHereAsync(long id) =>
        ExecuteAsync(id, "Confirmed — it is still here.", userId => adjustments.ConfirmStillHereAsync(CorrelationId, [id], userId));

    public Task<IActionResult> OnPostMoveAsync(long id) =>
        ExecuteAsync(id, "Item moved.", userId => adjustments.MoveAsync(
            CorrelationId, id, RowVersion(), MoveToLocationId ?? 0, Notes, userId));

    public Task<IActionResult> OnPostCorrectAsync(long id) => CorrectOnlyAsync(() =>
        ExecuteAsync(id, "Item corrected.", userId => adjustments.CorrectAsync(
            CorrelationId, id, RowVersion(), Quantity ?? 0, UsableWidthIn, UsableLengthIn, Notes, userId)));

    public Task<IActionResult> OnPostReleaseQuarantineAsync(long id) => CorrectOnlyAsync(() =>
        ExecuteAsync(id, "Released from quarantine.", userId => adjustments.ReleaseFromQuarantineAsync(
            CorrelationId, id, RowVersion(), Notes, userId)));

    public Task<IActionResult> OnPostRemoveAsync(long id) => CorrectOnlyAsync(() =>
        ExecuteAsync(id, "Removed from stock.", userId => adjustments.RemoveAsync(
            CorrelationId, id, RowVersion(), RemovalReason ?? throw new InvalidOperationException("Choose why this item is leaving stock."), Notes, userId)));

    private Task<IActionResult> CorrectOnlyAsync(Func<Task<IActionResult>> action) =>
        CanCorrect ? action() : Task.FromResult<IActionResult>(Forbid());

    private byte[] RowVersion() => Convert.FromBase64String(ExpectedRowVersionBase64);

    private async Task<IActionResult> ExecuteAsync(long id, string successMessage, Func<int, Task> action)
    {
        try
        {
            await action(int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value));
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or OperationConflictException or DbUpdateException)
        {
            // A failed save leaves its changes on the context; drop them so the page shows what is stored.
            db.ChangeTracker.Clear();
            Error = ex is DbUpdateException or FormatException ? "This item was changed by someone else. Check it and try again." : ex.Message;
            return await LoadAsync(id) ? Page() : NotFound();
        }

        TempData["ItemMessage"] = successMessage;
        return Url.IsLocalUrl(ReturnUrl) ? LocalRedirect(ReturnUrl!) : RedirectToPage(new { id });
    }

    private async Task<bool> LoadAsync(long id)
    {
        Item = await inventoryQuery.GetItemSummaryAsync(id);
        if (Item is null)
            return false;

        ExpectedRowVersionBase64 = Convert.ToBase64String(
            await db.InventoryItems.Where(x => x.InventoryItemId == id).Select(x => x.RowVersion).SingleAsync());
        if (InStock)
            MoveChoices = await ActiveMaterialSlotQuery.Create(db).Where(x => x.LocationCode != Item.LocationCode).ToListAsync();

        if (Item.ItemKind == InventoryItemKind.Drop)
            SourceSheet = await inventoryQuery.GetSourceSheetAsync(id);

        // InventoryQueryService is scoped and shares the request DbContext. EF Core contexts
        // permit only one active operation, so these reads must remain sequential.
        Reservations = await inventoryQuery.GetItemReservationsAsync(id);
        Transactions = await inventoryQuery.GetItemTransactionsAsync(id);
        Exceptions = await inventoryQuery.GetItemExceptionsAsync(id);

        return true;
    }
}
