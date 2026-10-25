using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MaterialLedger.Web.Pages.Nests;

[Authorize]
public class IndexModel(OpenNestClient openNest, OpenNestCutNestService cutNests, NestOpenHoldQueryService openHolds) : PageModel
{
    // Values are OpenNest's camelCase status names; it rejects anything else with 400.
    public static readonly IReadOnlyList<(string Value, string Label)> StatusOptions =
    [
        ("draft", "Draft"), ("quote", "Quote"), ("toBeCut", "To Be Cut"), ("hasBeenCut", "Has Been Cut"),
    ];

    // Ledger-side filter, never sent to OpenNest: cut nests that still have open holds.
    public const string CutHoldsOpenFilter = "cutHoldsOpen";
    public const string CutHoldsOpenLabel = "Cut, holds open";

    [BindProperty(SupportsGet = true)] public string? Status { get; set; } = "toBeCut";
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    public IReadOnlyList<OpenNestRecord> Nests { get; private set; } = [];
    public IReadOnlyDictionary<Guid, int> OpenHoldCounts { get; private set; } = new Dictionary<Guid, int>();
    public bool CutHoldsOpen => Status == CutHoldsOpenFilter;
    // The cut-holds-open scan stopped at its page bound, so older cut nests were not checked.
    public bool Truncated { get; private set; }
    public string? Error { get; private set; }

    public static string StatusLabel(string? status) =>
        StatusOptions.FirstOrDefault(x => string.Equals(x.Value, status, StringComparison.OrdinalIgnoreCase)).Label ?? status ?? "";

    // The record's units convert the header thickness; a server that predates them sends none,
    // and its nests show as inches.
    public static string MaterialText(OpenNestRecord nest) => MaterialText(nest, nest.ThicknessIn);

    public static string MaterialText(OpenNestRecord nest, decimal thicknessIn) =>
        string.Join(" ", new[] { nest.Material, nest.MaterialGrade, $"{thicknessIn:0.####}\"" }.Where(value => !string.IsNullOrWhiteSpace(value)));

    public int OpenHoldCount(OpenNestRecord nest) => OpenHoldCounts.GetValueOrDefault(nest.Id);

    public async Task OnGetAsync()
    {
        if (Status is not null && !CutHoldsOpen && !StatusOptions.Any(x => x.Value == Status)) { Error = "Choose a status from the list."; return; }
        var ct = HttpContext?.RequestAborted ?? default;
        try
        {
            if (CutHoldsOpen)
            {
                var counts = await openHolds.CountByNestAsync(cancellationToken: ct);
                var search = await cutNests.FindCutNestsAsync(counts.Keys.ToHashSet(), Search, ct);
                (Nests, Truncated, OpenHoldCounts) = (search.Nests, search.Truncated, counts);
            }
            else
            {
                Nests = (await openNest.QueryNestsAsync(new OpenNestQuery(Status, Search, Limit: 100), ct)).Items;
                OpenHoldCounts = await openHolds.CountByNestAsync(Nests.Select(n => n.Id).ToList(), ct);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { Error = "OpenNest nests could not be reached."; }
    }
}
