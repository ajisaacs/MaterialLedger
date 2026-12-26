using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Vendors;
using MaterialLedger.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Vendors;

[Authorize]
public class DetailsModel(MaterialLedgerDbContext db, VendorQueryService queries, VendorService vendors) : PageModel
{
    // From the address only: a posted Id must not point a contact change at another vendor.
    [FromRoute] public long Id { get; set; }
    [BindProperty(SupportsGet = true)] public long? VendorPartId { get; set; }
    [BindProperty] public NewPartInput NewPart { get; set; } = new();
    [BindProperty] public ContactInput Contact { get; set; } = new();
    /// <summary>The contact being edited or removed; null while adding one.</summary>
    [BindProperty] public long? ContactId { get; set; }
    [BindProperty] public Guid CorrelationId { get; set; }
    public Vendor? Vendor { get; private set; }
    public List<VendorPart> Parts { get; private set; } = [];
    public IReadOnlyList<PartActualPricePoint> Actuals { get; private set; } = [];
    public IReadOnlyList<PartQuotedPricePoint> Quotes { get; private set; } = [];
    public PartPriceSummary? Summary { get; private set; }
    public string? Error { get; private set; }
    public string? ContactError { get; private set; }
    public bool CanEdit => User.IsInRole("Programmer") || User.IsInRole("Manager");
    public async Task<IActionResult> OnGetAsync() { if (!await LoadAsync()) return NotFound(); return Page(); }
    public async Task<IActionResult> OnPostAddPartAsync() { if (!CanEdit) return Forbid(); try { var userId=int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value); var part=await vendors.CreateVendorPartAsync(Guid.NewGuid(),new(Id,NewPart.PartNumber,NewPart.Description,NewPart.MinimumOrderQty,NewPart.Unit),userId); return RedirectToPage(new { id=Id, vendorPartId=part.VendorPartId }); } catch(Exception ex) when(ex is ArgumentException or InvalidOperationException) { Error=ex.Message; if(!await LoadAsync()) return NotFound(); return Page(); } }

    // Every signed-in user can open this page, so every handler that changes something checks the role itself.
    public async Task<IActionResult> OnPostSaveContactAsync()
    {
        if (!CanEdit) return Forbid();
        try
        {
            if (ContactId is { } contactId) await vendors.UpdateContactAsync(Id, contactId, Contact.ToRequest());
            else await vendors.AddContactAsync(CorrelationId, Id, Contact.ToRequest(), int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value));
        }
        catch (KeyNotFoundException ex) { return await ContactGoneAsync(ex); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DbUpdateException or OperationConflictException)
        {
            ContactError = ex is OperationConflictException ? "This contact was already added. To add another, submit again." : VendorErrors.Message(ex);
            return await LoadAsync() ? Page() : NotFound();
        }
        TempData["ContactMessage"] = ContactId is null ? "Contact added." : "Contact saved.";
        return RedirectToPage(new { id = Id });
    }

    public async Task<IActionResult> OnPostRemoveContactAsync()
    {
        if (!CanEdit) return Forbid();
        try { await vendors.RemoveContactAsync(Id, ContactId ?? 0); }
        catch (Exception ex) when (ex is KeyNotFoundException or DbUpdateConcurrencyException) { return await ContactGoneAsync(ex); }
        TempData["ContactMessage"] = "Contact removed.";
        return RedirectToPage(new { id = Id });
    }

    private async Task<IActionResult> ContactGoneAsync(Exception ex)
    {
        if (!await LoadAsync()) return NotFound();
        Error = ex is KeyNotFoundException ? ex.Message : "This contact is no longer on this vendor.";
        Response.StatusCode = StatusCodes.Status404NotFound;
        return Page();
    }

    private async Task<bool> LoadAsync() { CorrelationId=Guid.NewGuid(); Vendor=await db.Vendors.AsNoTracking().Include(x=>x.Contacts.OrderBy(c=>c.VendorContactId)).SingleOrDefaultAsync(x=>x.VendorId==Id); if(Vendor is null) return false; Parts=await db.VendorParts.AsNoTracking().Where(x=>x.VendorId==Id).OrderBy(x=>x.PartNumber).ToListAsync(); if(VendorPartId is { } partId && Parts.Any(x=>x.VendorPartId==partId)) { Actuals=await queries.GetActualPriceHistoryAsync(partId); Quotes=await queries.GetQuotedPriceHistoryAsync(partId); Summary=await queries.GetPriceSummaryAsync(partId); } return true; }
}
public class NewPartInput { public string PartNumber { get; set; } = string.Empty; public string? Description { get; set; } public decimal? MinimumOrderQty { get; set; } public string? Unit { get; set; } }
