using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Materials;
using MaterialLedger.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Materials.OpenNestRules;

/// <summary>A family/grade/finish combination in the active catalog, with its thickness span.</summary>
public sealed record OpenNestCatalogOption(string MaterialFamily, string? Grade, string? Finish, decimal MinThicknessIn, decimal MaxThicknessIn, int Sizes)
{
    public string CatalogKey => OpenNestEntryInput.Join(MaterialFamily, Grade, Finish);
}

public class OpenNestEntryInput
{
    public string? MaterialFamily { get; set; }
    public string? Grade { get; set; }
    public string? Finish { get; set; }
    public decimal? MinThicknessIn { get; set; }
    public decimal? MaxThicknessIn { get; set; }

    /// <summary>
    /// The catalog material as one select value, <c>{family}|{grade}|{finish}</c>, so the same
    /// grade and finish under two families stay distinct options. Null until one is chosen.
    /// </summary>
    public string? CatalogKey
    {
        get => string.IsNullOrWhiteSpace(MaterialFamily) ? null : Join(MaterialFamily, Grade, Finish);
        set
        {
            var parts = (value ?? string.Empty).Split('|', 3);
            MaterialFamily = Blank(parts[0]);
            Grade = parts.Length > 1 ? Blank(parts[1]) : null;
            Finish = parts.Length > 2 ? Blank(parts[2]) : null;
        }
    }

    public static string Join(string family, string? grade, string? finish) => $"{family.Trim()}|{grade?.Trim()}|{finish?.Trim()}";
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Creates or edits an acceptance rule. Rows are added, removed and moved on the server, so the
/// order on screen is the order saved; nothing is stored until Save, which replaces the whole
/// ranked list through <see cref="OpenNestAcceptanceRuleService.SaveAsync"/>. An existing rule's
/// material and grade are fixed: renaming is a new rule plus a delete.
/// </summary>
[Authorize(Policy = MaterialLedgerPolicies.RequireProgrammerOrManager)]
public class EditModel(MaterialLedgerDbContext db, OpenNestAcceptanceRuleService rules) : PageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty] public string? Material { get; set; }
    [BindProperty] public string? Grade { get; set; }
    [BindProperty] public List<OpenNestEntryInput> Entries { get; set; } = [];
    [BindProperty] public Guid CorrelationId { get; set; }
    public IReadOnlyList<OpenNestCatalogOption> Catalog { get; private set; } = [];
    public IReadOnlyList<string> Families { get; private set; } = [];
    public long? ExistingRuleId { get; private set; }
    public string? Error { get; private set; }
    public bool IsNew => Id is null;

    public async Task<IActionResult> OnGetAsync()
    {
        CorrelationId = Guid.NewGuid();
        if (Id is { } id)
        {
            var rule = await db.OpenNestAcceptanceRules.AsNoTracking().Include(x => x.Entries)
                .SingleOrDefaultAsync(x => x.OpenNestAcceptanceRuleId == id);
            if (rule is null) return NotFound();
            (Material, Grade) = OpenNestRuleDisplay.SplitRuleKey(rule.ExternalKey);
            Entries = rule.Entries.OrderBy(e => e.Rank).Select(e => new OpenNestEntryInput
            {
                MaterialFamily = e.MaterialFamily, Grade = e.Grade, Finish = e.Finish,
                MinThicknessIn = e.MinThicknessIn, MaxThicknessIn = e.MaxThicknessIn,
            }).ToList();
        }
        if (Entries.Count == 0)
            Entries.Add(new OpenNestEntryInput());
        await LoadCatalogAsync();
        return Page();
    }

    public Task<IActionResult> OnPostAddAsync() => RedrawAsync(() => Entries.Add(new OpenNestEntryInput()));

    public Task<IActionResult> OnPostRemoveAsync(int index) => RedrawAsync(() =>
    {
        if (index >= 0 && index < Entries.Count) Entries.RemoveAt(index);
        if (Entries.Count == 0) Entries.Add(new OpenNestEntryInput());
    });

    public Task<IActionResult> OnPostMoveUpAsync(int index) => RedrawAsync(() => Swap(index, index - 1));

    public Task<IActionResult> OnPostMoveDownAsync(int index) => RedrawAsync(() => Swap(index, index + 1));

    public async Task<IActionResult> OnPostSaveAsync()
    {
        var (fixedKey, notFound) = await FixExistingKeyAsync();
        if (notFound) return NotFound();

        Error = Validate();
        string? key = null;
        if (Error is null)
        {
            key = OpenNestMaterialKey.ForRule(Material!, Grade);
            if (fixedKey is null)
            {
                ExistingRuleId = await db.OpenNestAcceptanceRules.Where(x => x.ExternalKey == key)
                    .Select(x => (long?)x.OpenNestAcceptanceRuleId).SingleOrDefaultAsync();
                var (material, grade) = OpenNestRuleDisplay.SplitRuleKey(key);
                if (ExistingRuleId is not null)
                    Error = $"A rule for {OpenNestRuleDisplay.Name(material, grade)} already exists. Edit it instead.";
            }
        }

        if (Error is null)
        {
            try
            {
                var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
                await rules.SaveAsync(CorrelationId, new SaveOpenNestAcceptanceRuleRequest(Material!, Grade,
                    Entries.Select(e => new OpenNestAcceptanceEntryRequest(e.MaterialFamily!, e.Grade, e.Finish, e.MinThicknessIn, e.MaxThicknessIn)).ToList()),
                    userId);
                var savedId = await db.OpenNestAcceptanceRules.Where(x => x.ExternalKey == key)
                    .Select(x => x.OpenNestAcceptanceRuleId).SingleAsync();
                return RedirectToPage("Details", new { id = savedId });
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationConflictException)
            {
                Error = ex.Message;
            }
        }

        // A failed save keeps the posted rows; a fresh correlation id lets the corrected rule save.
        CorrelationId = Guid.NewGuid();
        ModelState.Clear();
        await LoadCatalogAsync();
        return Page();
    }

    private string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Material))
            return "Enter the OpenNest material name, as OpenNest shows it (for example Steel).";
        if (Entries.Count == 0)
            return "List at least one acceptable catalog material.";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Entries.Count; i++)
        {
            var entry = Entries[i];
            if (string.IsNullOrWhiteSpace(entry.MaterialFamily))
                return $"Choose a catalog material for rank {i + 1}, or remove that row.";
            if (entry.MinThicknessIn <= 0 || entry.MaxThicknessIn <= 0)
                return $"Thickness limits for rank {i + 1} must be greater than zero.";
            if (entry.MinThicknessIn > entry.MaxThicknessIn)
                return $"The minimum thickness for rank {i + 1} is above its maximum.";
            var label = OpenNestRuleDisplay.Catalog(entry.MaterialFamily.Trim(), entry.Grade, entry.Finish);
            if (!seen.Add($"{label}|{entry.MinThicknessIn}|{entry.MaxThicknessIn}"))
                return $"{label} ({OpenNestRuleDisplay.Range(entry.MinThicknessIn, entry.MaxThicknessIn)}) is listed twice.";
        }
        return null;
    }

    private async Task<IActionResult> RedrawAsync(Action change)
    {
        var (_, notFound) = await FixExistingKeyAsync();
        if (notFound) return NotFound();
        change();
        // The rows moved, so the posted values in ModelState no longer line up with their indexes.
        ModelState.Clear();
        await LoadCatalogAsync();
        return Page();
    }

    /// <summary>An existing rule keeps its stored material and grade whatever was posted.</summary>
    private async Task<(string? Key, bool NotFound)> FixExistingKeyAsync()
    {
        if (Id is not { } id) return (null, false);
        var key = await db.OpenNestAcceptanceRules.Where(x => x.OpenNestAcceptanceRuleId == id)
            .Select(x => x.ExternalKey).SingleOrDefaultAsync();
        if (key is null) return (null, true);
        (Material, Grade) = OpenNestRuleDisplay.SplitRuleKey(key);
        return (key, false);
    }

    private void Swap(int a, int b)
    {
        if (a < 0 || b < 0 || a >= Entries.Count || b >= Entries.Count) return;
        (Entries[a], Entries[b]) = (Entries[b], Entries[a]);
    }

    private async Task LoadCatalogAsync()
    {
        var specs = await db.MaterialSpecs.AsNoTracking().Where(s => s.IsActive)
            .Select(s => new { s.MaterialFamily, s.Grade, s.Finish, s.ThicknessIn })
            .ToListAsync();
        var catalog = specs
            .GroupBy(s => (s.MaterialFamily, Grade: Blank(s.Grade), Finish: Blank(s.Finish)))
            .Select(g => new OpenNestCatalogOption(g.Key.MaterialFamily, g.Key.Grade, g.Key.Finish,
                g.Min(s => s.ThicknessIn), g.Max(s => s.ThicknessIn), g.Count()))
            .OrderBy(o => o.MaterialFamily).ThenBy(o => o.Grade).ThenBy(o => o.Finish)
            .ToList();

        // Match saved entries to the catalog's spelling, so the dependent selects find them; keep
        // an entry the active catalog no longer has as its own option rather than dropping it.
        foreach (var entry in Entries.Where(e => !string.IsNullOrWhiteSpace(e.MaterialFamily)))
        {
            var family = catalog.FirstOrDefault(o => Same(o.MaterialFamily, entry.MaterialFamily));
            if (family is not null) entry.MaterialFamily = family.MaterialFamily;
            var match = catalog.FirstOrDefault(o => Same(o.MaterialFamily, entry.MaterialFamily) && Same(o.Grade, entry.Grade) && Same(o.Finish, entry.Finish));
            if (match is not null)
            {
                entry.Grade = match.Grade;
                entry.Finish = match.Finish;
            }
            else
            {
                catalog.Add(new OpenNestCatalogOption(entry.MaterialFamily!.Trim(), Blank(entry.Grade), Blank(entry.Finish), 0, 0, 0));
            }
        }

        Catalog = catalog;
        Families = catalog.Select(o => o.MaterialFamily).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList();
    }

    private static bool Same(string? a, string? b) => string.Equals(Blank(a), Blank(b), StringComparison.OrdinalIgnoreCase);
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
