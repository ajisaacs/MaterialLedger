using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MaterialLedger.Web.Pages.Inventory;

public enum StockKind { Sheets, Drops }

[Authorize]
public class SearchModel(InventoryQueryService inventoryQuery) : PageModel
{
    /// <summary>Free text: every word must match the material, item code or location.</summary>
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    /// <summary>Only items nobody has confirmed lately, which cannot be held until someone does.</summary>
    [BindProperty(SupportsGet = true)] public bool StaleOnly { get; set; }
    [BindProperty(SupportsGet = true)] public decimal? ThicknessIn { get; set; }
    /// <summary>The smallest piece that will do. It matches stock lying either way round.</summary>
    [BindProperty(SupportsGet = true)] public decimal? MinUsableWidthIn { get; set; }
    [BindProperty(SupportsGet = true)] public decimal? MinUsableLengthIn { get; set; }
    /// <summary>Full sheets (single or bundled) or drops; both when null.</summary>
    [BindProperty(SupportsGet = true)] public StockKind? Kind { get; set; }
    [BindProperty(SupportsGet = true)] public bool AvailableOnly { get; set; } = true;

    // Links from other pages and old bookmarks name these; they join the search text, where they can be seen and changed.
    [BindProperty(SupportsGet = true)] public string? MaterialFamily { get; set; }
    [BindProperty(SupportsGet = true)] public string? Grade { get; set; }
    [BindProperty(SupportsGet = true)] public string? Finish { get; set; }
    [BindProperty(SupportsGet = true)] public string? LocationCode { get; set; }

    public IReadOnlyList<decimal> Thicknesses { get; private set; } = [];
    public List<InventoryItemSummary> Results { get; set; } = [];
    public bool CanReserve { get; set; }
    public bool CanRecordUse => User.IsInRole("Operator") || User.IsInRole("Manager");
    /// <summary>Items that match everything but are left out because nobody has confirmed them lately.</summary>
    public int HiddenStaleCount { get; private set; }

    public async Task OnGetAsync()
    {
        CanReserve = User.IsInRole("Programmer") || User.IsInRole("Manager");
        Q = string.Join(' ', new[] { Q, MaterialFamily, Grade, Finish, LocationCode }.Where(x => !string.IsNullOrWhiteSpace(x)));
        ModelState.Remove(nameof(Q)); // the box shows the joined text, not only what was posted
        // A link can ask for a thickness that is out of stock; it must still show as chosen.
        Thicknesses = (await inventoryQuery.GetThicknessesInStockAsync())
            .Concat(ThicknessIn is { } chosen ? [chosen] : []).Distinct().Order().ToList();
        var filter = new InventoryFilter(null, null, null, ThicknessIn, null,
            MinUsableWidthIn, MinUsableLengthIn, null, AvailableOnly && !StaleOnly,
            ItemKinds: Kind switch
            {
                StockKind.Sheets => [InventoryItemKind.FullSheetBundle, InventoryItemKind.FullSheet],
                StockKind.Drops => [InventoryItemKind.Drop],
                _ => null
            },
            SearchText: Q,
            StaleOnly: StaleOnly,
            SizeEitherWay: true);
        Results = (await inventoryQuery.SearchAsync(filter)).ToList();
        if (filter.AvailableOnly)
            HiddenStaleCount = await inventoryQuery.CountAsync(filter with { AvailableOnly = false, StaleOnly = true });
    }

    /// <summary>This search again, showing only the items that need confirming.</summary>
    public string StaleOnlyUrl => Request.Path + QueryString.Create(Request.Query
        .Where(x => x.Key != nameof(StaleOnly))
        .Append(new(nameof(StaleOnly), "true")));
}
