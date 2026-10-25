using MaterialLedger.Data;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Materials;
using MaterialLedger.Data.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Materials.OpenNestRules;

/// <summary>One preview line: an exact mapping (rank 0) or a rule entry, with the specs it gave at that thickness.</summary>
public sealed record OpenNestPreviewRow(int Rank, string Source, string Range, bool InRange, IReadOnlyList<MaterialSpec> Specs);

/// <summary>
/// One rule, its exact mappings, and a preview at a thickness. The preview calls
/// <see cref="OpenNestAcceptanceRuleService.ResolveAsync"/>, the same resolution as
/// <c>GET /api/stock/opennest</c>, so it shows what OpenNest would be offered.
/// </summary>
[Authorize]
public class DetailsModel(MaterialLedgerDbContext db, OpenNestAcceptanceRuleService rules) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Thickness { get; set; }
    public OpenNestAcceptanceRule? Rule { get; private set; }
    public string Material { get; private set; } = string.Empty;
    public string Grade { get; private set; } = string.Empty;
    public IReadOnlyList<OpenNestOverrideRow> Overrides { get; private set; } = [];
    public IReadOnlyList<GaugeTable.Entry> GaugeSuggestions { get; private set; } = [];
    public decimal? PreviewThicknessIn { get; private set; }
    public string? PreviewGaugeLabel { get; private set; }
    public IReadOnlyList<OpenNestPreviewRow> Preview { get; private set; } = [];
    public string? Error { get; private set; }
    public bool CanEdit => User.IsInRole("Programmer") || User.IsInRole("Manager");

    public async Task<IActionResult> OnGetAsync(long id)
    {
        Rule = await db.OpenNestAcceptanceRules.AsNoTracking()
            .Include(x => x.Entries)
            .Include(x => x.UpdatedByUser)
            .SingleOrDefaultAsync(x => x.OpenNestAcceptanceRuleId == id);
        if (Rule is null) return NotFound();

        (Material, Grade) = OpenNestRuleDisplay.SplitRuleKey(Rule.ExternalKey);
        GaugeSuggestions = ThicknessInput.Suggestions(Material).ToList();
        var prefix = Rule.ExternalKey + "|";
        Overrides = (await db.MaterialSpecExternalMappings.AsNoTracking()
                .Include(x => x.MaterialSpec)
                .Where(x => x.ExternalSystem == "OpenNest" && x.ExternalKey.StartsWith(prefix))
                .OrderBy(x => x.ExternalKey)
                .ToListAsync())
            .Select(OpenNestRuleDisplay.Override)
            .Where(x => x.RuleKey == Rule.ExternalKey)
            .ToList();

        if (string.IsNullOrWhiteSpace(Thickness))
            return Page();
        if (!ThicknessInput.TryParse(Thickness, Material, out var thicknessIn, out var gaugeLabel))
        {
            Error = "Enter a thickness in inches (0.0598), a fraction (3/16) or a gauge (16ga).";
            return Page();
        }

        PreviewThicknessIn = thicknessIn;
        PreviewGaugeLabel = gaugeLabel;
        var acceptance = await rules.ResolveAsync(Material, Grade, thicknessIn, HttpContext.RequestAborted);
        var specIds = acceptance.Specs.Select(s => s.MaterialSpecId).ToList();
        var specs = await db.MaterialSpecs.AsNoTracking().Where(s => specIds.Contains(s.MaterialSpecId)).ToDictionaryAsync(s => s.MaterialSpecId);
        IReadOnlyList<MaterialSpec> SpecsAt(int rank) =>
            acceptance.Specs.Where(s => s.Rank == rank).Select(s => specs[s.MaterialSpecId]).ToList();

        var rows = new List<OpenNestPreviewRow>();
        var exact = SpecsAt(0);
        if (exact.Count > 0)
            rows.Add(new OpenNestPreviewRow(0, "Exact mapping", "This thickness only", true, exact));
        rows.AddRange(Rule.Entries.OrderBy(e => e.Rank).Select(e => new OpenNestPreviewRow(
            e.Rank,
            OpenNestRuleDisplay.Catalog(e.MaterialFamily, e.Grade, e.Finish),
            OpenNestRuleDisplay.Range(e.MinThicknessIn, e.MaxThicknessIn),
            (e.MinThicknessIn is null || thicknessIn >= e.MinThicknessIn - NestingStockQueryService.ThicknessToleranceIn)
                && (e.MaxThicknessIn is null || thicknessIn <= e.MaxThicknessIn + NestingStockQueryService.ThicknessToleranceIn),
            SpecsAt(e.Rank))));
        Preview = rows;
        return Page();
    }
}
