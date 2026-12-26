using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Closeout;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Receiving;
using MaterialLedger.Web.Authorization;
using MaterialLedger.Web.Pages.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Receiving;

[Authorize(Policy = MaterialLedgerPolicies.RequireProgrammerOrManager)]
public class NewReceiptModel(MaterialLedgerDbContext db, ReceiveMaterialService receiveMaterial) : PageModel
{
    [BindProperty] public long? LocationId { get; set; }
    [BindProperty] public Guid CorrelationId { get; set; }
    [BindProperty] public long? PoLineId { get; set; }
    [BindProperty] public long? ExistingMaterialSpecId { get; set; }
    [BindProperty] public decimal? Quantity { get; set; }
    [BindProperty] public decimal? UsableWidthIn { get; set; }
    [BindProperty] public decimal? UsableLengthIn { get; set; }
    [BindProperty] public ShapeClassification ShapeClassification { get; set; } = ShapeClassification.Rectangular;
    [BindProperty] public bool IsQuarantined { get; set; }
    [BindProperty] public long? VendorId { get; set; }
    [BindProperty] public string PurchaseOrderNumber { get; set; } = string.Empty;
    [BindProperty] public string? ReceiptNumber { get; set; }
    [BindProperty] public long? VendorPartId { get; set; }
    [BindProperty] public string? HeatLotNumber { get; set; }
    [BindProperty] public decimal? CostPerUnit { get; set; }
    [BindProperty] public string? Notes { get; set; }

    public List<SelectListItem> SlotItems { get; set; } = [];
    public PurchaseOrderLine? PurchaseOrderLine { get; set; }
    public List<MaterialSpec> AvailableSpecs { get; set; } = [];
    public List<Vendor> AvailableVendors { get; set; } = [];
    public List<VendorPart> AvailableVendorParts { get; set; } = [];
    public string? Error { get; set; }

    /// <summary>A size or cost that is missing from the order can be entered here; one that is on it is locked.</summary>
    public bool OrderHasSize => PurchaseOrderLine is { UsableWidthIn: > 0, UsableLengthIn: > 0 };

    /// <summary>Open "More details" again when it holds something the person entered.</summary>
    public bool HasMoreDetails => ShapeClassification != ShapeClassification.Rectangular || ReceiptNumber is not null || Notes is not null
        || (PurchaseOrderLine is null && VendorPartId is not null)
        || (PurchaseOrderLine?.UnitPrice is null && (CostPerUnit is not null || PostedValues.IsUnreadable(ModelState, nameof(CostPerUnit))));

    public async Task<IActionResult> OnGetAsync(long? locationId, long? poLineId)
    {
        if (locationId is not null && await db.InventoryLocations.FindAsync(locationId.Value) is null) return NotFound();
        LocationId = locationId; PoLineId = poLineId; CorrelationId = Guid.NewGuid(); await LoadOptionsAsync();
        if (poLineId is not null)
        {
            PurchaseOrderLine = await LoadPoLineAsync(poLineId.Value);
            if (PurchaseOrderLine is null) return NotFound();
            PopulateFromPoLine();
            Quantity = PurchaseOrderLine.QuantityOrdered - PurchaseOrderLine.QuantityReceived;
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadOptionsAsync();
        if (PoLineId is not null) { PurchaseOrderLine = await LoadPoLineAsync(PoLineId.Value); if (PurchaseOrderLine is null) return NotFound(); PopulateFromPoLine(); }
        Error = FindInputError();
        if (Error is not null) return Page();
        try
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var itemKind = Quantity > 1 ? InventoryItemKind.FullSheetBundle : InventoryItemKind.FullSheet;
            var request = new ReceiveMaterialRequest(LocationId!.Value, ExistingMaterialSpecId!.Value, itemKind, Quantity!.Value, UsableWidthIn, UsableLengthIn,
                ShapeClassification, IsQuarantined, VendorId, PurchaseOrderNumber, ReceiptNumber, VendorPartId, HeatLotNumber, CostPerUnit, Notes, PoLineId);
            var result = await receiveMaterial.ReceiveMaterialAsync(CorrelationId, request, userId);
            return RedirectToPage("Success", new { code = result.Result.PublicItemCode, locationId = LocationId, purchaseOrderId = PurchaseOrderLine?.PurchaseOrderId });
        }
        catch (Exception ex) when (DirectUseService.IsDeadlock(ex))
        {
            Error = DirectUseService.SubmitAgainMessage;
            return Page();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OperationConflictException)
        {
            Error = ex is OperationConflictException
                ? "This form was already submitted with different values — please review and resubmit."
                : ex.Message;
            return Page();
        }
    }

    private string? FindInputError()
    {
        if (LocationId is null) return "Choose a location.";
        // A PO line's material is fixed by the order, so it does not have to be in the current catalog.
        if (PurchaseOrderLine is null && AvailableSpecs.All(s => s.MaterialSpecId != ExistingMaterialSpecId)) return "Choose an available material and thickness from the catalog.";
        if (Quantity is null || Quantity < 1 || Quantity != decimal.Truncate(Quantity.Value)) return "Quantity must be a whole number of at least 1.";
        if (string.IsNullOrWhiteSpace(PurchaseOrderNumber)) return "Enter the PO number.";
        // Values on the order replace whatever was posted.
        var unreadable = OrderHasSize ? null : PostedValues.FirstNumberError(ModelState, "", (nameof(UsableWidthIn), "Usable width"), (nameof(UsableLengthIn), "Usable length"));
        if (PurchaseOrderLine?.UnitPrice is null) unreadable ??= PostedValues.FirstNumberError(ModelState, "", (nameof(CostPerUnit), "Cost per unit"));
        return unreadable ?? (SheetSize.IsValid(UsableWidthIn, UsableLengthIn) ? null : SheetSize.Error);
    }

    private void PopulateFromPoLine() { var line=PurchaseOrderLine!; ExistingMaterialSpecId=line.MaterialSpecId; VendorId=line.PurchaseOrder!.VendorId; PurchaseOrderNumber=line.PurchaseOrder.PurchaseOrderNumber; VendorPartId=line.VendorPartId; CostPerUnit=line.UnitPrice ?? CostPerUnit; if (OrderHasSize) { UsableWidthIn=line.UsableWidthIn; UsableLengthIn=line.UsableLengthIn; } }
    private Task<PurchaseOrderLine?> LoadPoLineAsync(long id) => db.PurchaseOrderLines.AsNoTracking().Include(x=>x.MaterialSpec).Include(x=>x.PurchaseOrder).ThenInclude(x=>x!.Vendor).Include(x=>x.VendorPart).SingleOrDefaultAsync(x=>x.PurchaseOrderLineId==id);
    private async Task LoadOptionsAsync()
    {
        SlotItems = SlotOptions.Create(await ActiveMaterialSlotQuery.Create(db).AsNoTracking().ToListAsync());
        if (LocationId is not null)
            SlotItems = SlotOptions.Including(SlotItems, LocationId, await db.InventoryLocations.Where(x => x.InventoryLocationId == LocationId).Select(x => x.LocationCode).SingleOrDefaultAsync());
        AvailableSpecs=await db.MaterialSpecs.AsNoTracking().Where(x=>x.IsActive).OrderBy(x=>x.MaterialFamily).ThenBy(x=>x.Grade).ThenBy(x=>x.Finish).ThenBy(x=>x.ThicknessIn).ToListAsync();
        AvailableVendors=await db.Vendors.AsNoTracking().Where(x=>x.IsActive).OrderBy(x=>x.Name).ToListAsync();
        AvailableVendorParts=await db.VendorParts.AsNoTracking().Where(x=>x.IsActive).OrderBy(x=>x.VendorId).ThenBy(x=>x.PartNumber).ToListAsync();
    }
}
