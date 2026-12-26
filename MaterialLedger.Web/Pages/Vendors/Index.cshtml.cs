using System.Security.Claims;
using MaterialLedger.Data.Vendors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Vendors;

[Authorize]
public class IndexModel(VendorQueryService queries, VendorService vendors) : PageModel
{
    [BindProperty] public VendorInput Input { get; set; } = new();
    [BindProperty] public ContactInput Contact { get; set; } = new();
    public IReadOnlyList<MaterialLedger.Data.Models.Vendor> Vendors { get; private set; } = [];
    public string? Error { get; private set; }
    public bool CanAdd => User.IsInRole("Programmer") || User.IsInRole("Manager");

    /// <summary>The first contact, and how many more there are.</summary>
    public static string ContactText(MaterialLedger.Data.Models.Vendor vendor)
    {
        if (vendor.Contacts is not [var first, ..]) return "—";
        var more = vendor.Contacts.Count - 1;
        return (first.Name ?? first.Email ?? first.Phone) + (more > 0 ? $" +{more} more" : "");
    }

    public async Task OnGetAsync() => Vendors = await queries.GetVendorsAsync();

    public async Task<IActionResult> OnPostAsync()
    {
        // Every signed-in user can open this page, so adding checks the role itself.
        if (!CanAdd) return Forbid();
        try
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var vendor = await vendors.CreateVendorAsync(Guid.NewGuid(), Input.ToCreate(Contact), userId);
            TempData["VendorMessage"] = $"Added {vendor.Name}.";
            return RedirectToPage();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DbUpdateException)
        {
            Error = VendorErrors.Message(ex);
            Vendors = await queries.GetVendorsAsync();
            return Page();
        }
    }
}
