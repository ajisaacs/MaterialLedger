using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.PurchaseOrders;
using MaterialLedger.Data.Vendors;
using MaterialLedger.Web.Authorization;
using MaterialLedger.Web.Pages.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.PurchaseOrders;

[Authorize(Policy = MaterialLedgerPolicies.RequireProgrammerOrManager)]
public class CreateModel(MaterialLedgerDbContext db, PurchaseOrderService purchaseOrderService, VendorService vendorService) : PageModel
{
    public const int MaxLines = 20;

    [BindProperty] public long VendorId { get; set; }
    [BindProperty] public string? NewVendorName { get; set; }
    [BindProperty] public string PurchaseOrderNumber { get; set; } = string.Empty;
    [BindProperty] public DateOnly? OrderDate { get; set; }
    [BindProperty] public string? Notes { get; set; }
    [BindProperty] public Guid CorrelationId { get; set; }
    [BindProperty] public List<PurchaseOrderLineInput> Lines { get; set; } = [];

    public List<MaterialSpec> AvailableSpecs { get; set; } = [];
    public List<Vendor> AvailableVendors { get; set; } = [];
    public List<VendorPart> AvailableVendorParts { get; set; } = [];
    public string? Error { get; set; }

    public async Task OnGetAsync()
    {
        await LoadAsync();
        CorrelationId = Guid.NewGuid();
        Lines = [new PurchaseOrderLineInput()];
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadAsync();
        if (Lines.Count == 0) Lines = [new PurchaseOrderLineInput()];
        Error = FindInputError();
        if (Error is not null) return Page();
        try
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            if (!string.IsNullOrWhiteSpace(NewVendorName))
                VendorId = (await vendorService.FindOrCreateActiveVendorAsync(NewVendorName, userId)).VendorId;
            if (VendorId <= 0) throw new ArgumentException("Choose an active vendor or enter a new vendor name.");

            var lineRequests = new List<PurchaseOrderLineRequest>();
            foreach (var line in Lines)
            {
                if (line.IsBlank) continue;
                if (!string.IsNullOrWhiteSpace(line.NewVendorPartNumber))
                    line.VendorPartId = (await vendorService.FindOrCreateActivePartAsync(VendorId, line.NewVendorPartNumber, userId))!.VendorPartId;
                lineRequests.Add(new PurchaseOrderLineRequest(line.ExistingMaterialSpecId!.Value, line.VendorPartId,
                    line.VendorDescription, line.QuantityOrdered!.Value, line.UsableWidthIn, line.UsableLengthIn,
                    line.UnitPrice, line.QuotedDeliveryDate));
            }

            var request = new CreatePurchaseOrderRequest(VendorId, PurchaseOrderNumber, OrderDate, Notes, lineRequests);
            var purchaseOrderId = await purchaseOrderService.CreatePurchaseOrderAsync(CorrelationId, request, userId);
            return RedirectToPage("Details", new { id = purchaseOrderId });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OperationConflictException)
        {
            Error = ex is OperationConflictException
                ? "This form was already submitted with different values — please review and resubmit."
                : ex.Message;
            return Page();
        }
    }

    /// <summary>Checked before anything is saved, so a mistake on one line does not leave a new vendor or part behind.</summary>
    private string? FindInputError()
    {
        if (Lines.Count > MaxLines) return $"An order can have up to {MaxLines} lines. Enter the rest as another order.";
        if (string.IsNullOrWhiteSpace(PurchaseOrderNumber)) return "Enter the PO number.";
        if (PostedValues.IsUnreadable(ModelState, nameof(OrderDate))) return "Order date must be a date.";

        for (var i = 0; i < Lines.Count; i++)
        {
            var line = Lines[i];
            var prefix = $"Lines[{i}].";
            var unreadable = PostedValues.FirstNumberError(ModelState, prefix,
                (nameof(line.QuantityOrdered), "Quantity"), (nameof(line.UsableWidthIn), "Usable width"),
                (nameof(line.UsableLengthIn), "Usable length"), (nameof(line.UnitPrice), "Unit price"))
                ?? (PostedValues.IsUnreadable(ModelState, prefix + nameof(line.QuotedDeliveryDate)) ? "Quoted delivery date must be a date." : null);
            if (unreadable is not null) return $"Line {i + 1}: {unreadable}";
            if (line.IsBlank) continue;
            if (line.ExistingMaterialSpecId is null) return $"Line {i + 1}: Choose a material and thickness.";
            if (line.QuantityOrdered is null || line.QuantityOrdered < 1 || line.QuantityOrdered != decimal.Truncate(line.QuantityOrdered.Value))
                return $"Line {i + 1}: Quantity must be a whole number of at least 1.";
            if (!SheetSize.IsValid(line.UsableWidthIn, line.UsableLengthIn)) return $"Line {i + 1}: {SheetSize.Error}";
        }
        return Lines.All(x => x.IsBlank) ? "Choose a material and enter a quantity on at least one line." : null;
    }

    /// <summary>Open a line's "More" part again when something in it was filled in.</summary>
    public bool HasMore(int index)
    {
        var line = Lines[index];
        return line.VendorPartId is not null || line.NewVendorPartNumber is not null || line.VendorDescription is not null
            || line.UnitPrice is not null || line.QuotedDeliveryDate is not null
            || PostedValues.IsUnreadable(ModelState, $"Lines[{index}].{nameof(line.UnitPrice)}")
            || PostedValues.IsUnreadable(ModelState, $"Lines[{index}].{nameof(line.QuotedDeliveryDate)}");
    }

    private async Task LoadAsync()
    {
        AvailableSpecs = await db.MaterialSpecs.AsNoTracking().Where(x => x.IsActive)
            .OrderBy(x => x.MaterialFamily).ThenBy(x => x.Grade).ThenBy(x => x.Finish).ThenBy(x => x.ThicknessIn).ToListAsync();
        AvailableVendors = await db.Vendors.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Name).ToListAsync();
        AvailableVendorParts = await db.VendorParts.AsNoTracking().Where(x => x.IsActive)
            .OrderBy(x => x.VendorId).ThenBy(x => x.PartNumber).ToListAsync();
    }
}

public class PurchaseOrderLineInput
{
    public long? ExistingMaterialSpecId { get; set; }
    public long? VendorPartId { get; set; }
    public string? NewVendorPartNumber { get; set; }
    public string? VendorDescription { get; set; }
    public decimal? QuantityOrdered { get; set; }
    public decimal? UnitPrice { get; set; }
    public decimal? UsableWidthIn { get; set; }
    public decimal? UsableLengthIn { get; set; }
    public DateOnly? QuotedDeliveryDate { get; set; }

    public bool IsBlank => ExistingMaterialSpecId is null && QuantityOrdered is null or 0
        && string.IsNullOrWhiteSpace(VendorDescription) && string.IsNullOrWhiteSpace(NewVendorPartNumber)
        && VendorPartId is null && UnitPrice is null && UsableWidthIn is null
        && UsableLengthIn is null && QuotedDeliveryDate is null;
}
