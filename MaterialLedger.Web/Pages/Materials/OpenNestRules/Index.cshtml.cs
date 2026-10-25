using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Materials;
using MaterialLedger.Data.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Materials.OpenNestRules;

/// <summary>
/// Every OpenNest acceptance rule with its ranked entries, and the exact mappings that come ahead
/// of them at rank 0. Anyone signed in can read it; programmers and managers change rules, the
/// same people who approve exact mappings on a nest.
/// </summary>
[Authorize]
public class IndexModel(MaterialLedgerDbContext db, OpenNestAcceptanceRuleService rules) : PageModel
{
    [BindProperty] public Guid CorrelationId { get; set; }
    public IReadOnlyList<OpenNestAcceptanceRule> Rules { get; private set; } = [];
    public IReadOnlyList<OpenNestOverrideRow> Overrides { get; private set; } = [];
    public string? Deleted { get; private set; }
    public string? Error { get; private set; }
    public bool CanEdit => User.IsInRole("Programmer") || User.IsInRole("Manager");

    public async Task OnGetAsync(string? deleted)
    {
        Deleted = deleted;
        await LoadAsync();
    }

    public async Task<IActionResult> OnPostDeleteAsync(long id)
    {
        if (!CanEdit) return Forbid();
        var key = await db.OpenNestAcceptanceRules.Where(x => x.OpenNestAcceptanceRuleId == id).Select(x => x.ExternalKey).SingleOrDefaultAsync();
        try
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            await rules.DeleteAsync(CorrelationId, id, userId);
            var (material, grade) = OpenNestRuleDisplay.SplitRuleKey(key ?? string.Empty);
            return RedirectToPage(new { deleted = OpenNestRuleDisplay.Name(material, grade) });
        }
        catch (InvalidOperationException ex)
        {
            Error = ex.Message;
            await LoadAsync();
            return Page();
        }
    }

    private async Task LoadAsync()
    {
        Rules = await db.OpenNestAcceptanceRules.AsNoTracking()
            .Include(x => x.Entries)
            .Include(x => x.UpdatedByUser)
            .OrderBy(x => x.ExternalKey)
            .ToListAsync();
        Overrides = (await db.MaterialSpecExternalMappings.AsNoTracking()
                .Include(x => x.MaterialSpec)
                .Where(x => x.ExternalSystem == "OpenNest")
                .OrderBy(x => x.ExternalKey)
                .ToListAsync())
            .Select(OpenNestRuleDisplay.Override)
            .ToList();
    }
}
