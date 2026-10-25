using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Census;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Materials;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Authorization;
using MaterialLedger.Web.Pages.Shared;
using MaterialLedger.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Nests;

[Authorize]
public class DetailsModel(
    OpenNestClient openNest,
    MaterialLedgerDbContext db,
    InventoryQueryService inventory,
    OpenNestMaterialMappingService mappings,
    OpenNestAcceptanceRuleService acceptance,
    ReservationService reservations,
    OpeningBalanceService openingBalance) : PageModel
{
    private const string UnreachableError = "OpenNest nests could not be reached.";

    [BindProperty] public long? MaterialSpecId { get; set; }
    [BindProperty] public string? MaterialGroupKey { get; set; }
    [BindProperty] public Guid CorrelationId { get; set; }
    [BindProperty] public long FoundSheetLocationId { get; set; }
    [BindProperty] public decimal FoundSheetWidthIn { get; set; }
    [BindProperty] public decimal FoundSheetLengthIn { get; set; }
    [BindProperty] public decimal FoundSheetQuantity { get; set; }
    [BindProperty] public string? FoundSheetNotes { get; set; }
    public OpenNestRecord? Nest { get; private set; }
    public IReadOnlyList<OpenNestPartCount> Parts { get; private set; } = [];
    // OpenNest.Server answers 404 for /sheets until that endpoint is deployed; the nest itself still shows.
    public bool SheetsUnavailable { get; private set; }
    public bool AlreadyCut => string.Equals(Nest?.Status, "hasBeenCut", StringComparison.OrdinalIgnoreCase);
    public MaterialSpecExternalMapping? Mapping { get; private set; }
    // True when an acceptance rule names this OpenNest material + grade, whatever it resolves to.
    public bool HasAcceptanceRule { get; private set; }
    /// <summary>The catalog materials hold planning searches, in rank order (0 = exact mapping).</summary>
    public IReadOnlyList<NestAcceptedSpec> AcceptedSpecs { get; private set; } = [];
    public NestAcceptedSpec? PreferredSpec => AcceptedSpecs.FirstOrDefault();
    public MaterialSpec? PreferredMaterialSpec { get; private set; }
    public IReadOnlyList<MaterialSpec> MaterialSpecs { get; private set; } = [];
    public IReadOnlyList<CatalogMaterialGroup> MaterialGroups { get; private set; } = [];
    public IReadOnlyList<InventoryItemSummary> AvailableItems { get; private set; } = [];
    // The nest's units as OpenNest reported them; sheet sizes here are always converted to inches.
    public string? SheetUnits { get; private set; }

    /// <summary>
    /// The nest's thickness in inches. OpenNest's header thickness is in the nest's own units,
    /// which only <c>/sheets</c> reports, so a millimeter nest converts here before any
    /// mapping key, acceptance rule or display uses it.
    /// </summary>
    public decimal ThicknessIn { get; private set; }
    public IReadOnlyList<NestSheetSlot> ProgramSheets { get; private set; } = [];
    public IReadOnlyList<ProgramSheetRequirement> ProgramSheetRequirements { get; private set; } = [];
    public ReservationPlan Plan { get; private set; } = new([], [], []);
    public IReadOnlyList<ProgramSheetShortfall> ProgramSheetShortfalls { get; private set; } = [];
    public IReadOnlyList<MaterialReservation> ProgramReservations { get; private set; } = [];
    public IReadOnlyList<InventoryLocation> MaterialLocations { get; private set; } = [];
    public bool ShowFoundSheetDialog { get; private set; }
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        await LoadAsync(id);
        return Nest is null && Error is null ? NotFound() : Page();
    }

    public async Task<IActionResult> OnPostMapAsync(Guid id)
    {
        if (!User.IsInRole("Programmer") && !User.IsInRole("Manager")) return Forbid();
        await LoadAsync(id);
        if (Nest is null) return Error is not null ? Page() : NotFound();

        try
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            await mappings.MapAsync(CorrelationId, new MapOpenNestMaterialRequest(Nest.Material ?? "", Nest.MaterialGrade ?? "", ThicknessIn, MaterialSpecId ?? 0), userId);
            return RedirectToPage(new { id });
        }
        catch (InvalidOperationException ex)
        {
            Error = ex.Message;
            await LoadAsync(id);
            return Page();
        }
    }

    public async Task<IActionResult> OnPostReserveProgramSheetsAsync(Guid id)
    {
        if (!User.IsInRole("Programmer") && !User.IsInRole("Manager")) return Forbid();
        await LoadAsync(id);
        if (Nest is null) return Error is null ? NotFound() : Page();
        if (SheetsUnavailable)
        {
            Error = "OpenNest did not return sheet sizes for this nest, so no holds can be created yet.";
            return Page();
        }
        if (AcceptedSpecs.Count == 0 || ProgramSheetRequirements.Count == 0)
        {
            Error = "Map the OpenNest material or give it an acceptance rule, and confirm its program sheet sizes, before creating holds.";
            return Page();
        }

        var plan = BuildReservationPlan();
        if (plan.Shortfalls.Count > 0)
        {
            ProgramSheetShortfalls = plan.Shortfalls;
            SelectFirstShortfall();
            ShowFoundSheetDialog = true;
            Error = "No holds were created. Record a found sheet or continue the inventory search, then the program will be checked again.";
            return Page();
        }

        return await CreateReservationBatchAsync(id, plan);
    }

    public async Task<IActionResult> OnPostRecordFoundSheetAsync(Guid id)
    {
        if (!User.IsInRole("Programmer") && !User.IsInRole("Manager")) return Forbid();
        await LoadAsync(id);
        if (Nest is null && Error is not null) return Page();
        if (Nest is null || PreferredSpec is null) return NotFound();

        var plan = BuildReservationPlan();
        var shortfall = plan.Shortfalls.SingleOrDefault(x => x.WidthIn == FoundSheetWidthIn && x.LengthIn == FoundSheetLengthIn);
        var location = MaterialLocations.SingleOrDefault(x => x.InventoryLocationId == FoundSheetLocationId);
        if (shortfall is null || location is null || FoundSheetQuantity < 1 || FoundSheetQuantity != decimal.Truncate(FoundSheetQuantity) || FoundSheetQuantity > shortfall.Quantity)
        {
            ProgramSheetShortfalls = plan.Shortfalls;
            SelectFirstShortfall();
            ShowFoundSheetDialog = true;
            Error = "Choose one current shortage, an active material slot, and a whole-sheet quantity no greater than the shortage.";
            return Page();
        }

        try
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var notes = string.IsNullOrWhiteSpace(FoundSheetNotes)
                ? $"Found while preparing nest {Nest.Name}."
                : $"Found while preparing nest {Nest.Name}. {FoundSheetNotes.Trim()}";
            // Each found drop remains a distinct, auditable physical item rather than being merged
            // into a bundle. This preserves the one-sheet-per-reservation rule. It is recorded as the
            // preferred accepted material, so the recheck holds it ahead of any substitute.
            for (var count = 0; count < FoundSheetQuantity; count++)
            {
                await openingBalance.RecordOpeningBalanceAsync(Guid.NewGuid(), new OpeningBalanceRequest(
                    location.InventoryLocationId, PreferredSpec.MaterialSpecId, InventoryItemKind.Drop, 1,
                    FoundSheetWidthIn, FoundSheetLengthIn, ShapeClassification.Rectangular, false, notes), userId);
            }

            await LoadAsync(id);
            var refreshedPlan = BuildReservationPlan();
            if (refreshedPlan.Shortfalls.Count > 0)
            {
                ProgramSheetShortfalls = refreshedPlan.Shortfalls;
                SelectFirstShortfall();
                ShowFoundSheetDialog = true;
                Error = "The found sheet was recorded, but other program sheet sizes are still short. No holds were created.";
                return Page();
            }
            return await CreateReservationBatchAsync(id, refreshedPlan);
        }
        catch (InvalidOperationException ex)
        {
            Error = $"No holds were created: {ex.Message}";
            await LoadAsync(id);
            return Page();
        }
    }

    private async Task LoadAsync(Guid id)
    {
        OpenNestSheets? sheets;
        try
        {
            Nest = await openNest.GetNestAsync(id, HttpContext.RequestAborted);
            if (Nest is null) return;
            sheets = await openNest.GetSheetsAsync(id, HttpContext.RequestAborted);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Nest = null;
            Error = UnreachableError;
            return;
        }

        SheetsUnavailable = sheets is null;
        Parts = sheets?.Parts ?? [];
        SheetUnits = sheets?.Units;
        ThicknessIn = ToInches(Nest.Thickness, SheetUnits);
        ProgramSheets = NestHoldPlanner.Slots(sheets);
        ProgramSheetRequirements = NestHoldPlanner.Requirements(ProgramSheets);

        ProgramReservations = await db.MaterialReservations
            .Include(reservation => reservation.InventoryItem)!.ThenInclude(item => item!.InventoryLocation)
            .Where(reservation => reservation.OpenNestNestId == id
                && (reservation.Status == ReservationStatus.Proposed
                    || reservation.Status == ReservationStatus.Approved
                    || reservation.Status == ReservationStatus.AwaitingCloseout))
            .OrderByDescending(reservation => reservation.CreatedAtUtc)
            .ThenByDescending(reservation => reservation.MaterialReservationId)
            .ToListAsync();

        MaterialSpecs = await db.MaterialSpecs.Where(x => x.IsActive).OrderBy(x => x.DisplayName).ToListAsync();
        MaterialLocations = await ActiveMaterialSlotQuery.Create(db).ToListAsync();
        MaterialGroups = MaterialSpecs
            .GroupBy(spec => new { spec.MaterialFamily, spec.Grade, spec.Finish })
            .Select((group, index) => new CatalogMaterialGroup(
                $"material-{index}",
                string.Join(" ", new[] { group.Key.MaterialFamily, group.Key.Grade, group.Key.Finish }.Where(value => !string.IsNullOrWhiteSpace(value))),
                group.OrderBy(spec => spec.ThicknessIn).ToList()))
            .ToList();
        var materialKey = MaterialKey(Nest, ThicknessIn);
        Mapping = materialKey is null ? null : await db.MaterialSpecExternalMappings
            .Include(x => x.MaterialSpec)
            .Where(x => x.ExternalSystem == "OpenNest" && x.ExternalKey == materialKey && x.Status == ExternalMappingStatus.Approved)
            .SingleOrDefaultAsync();
        MaterialSpecId ??= Mapping?.MaterialSpecId;
        MaterialGroupKey ??= MaterialGroups.SingleOrDefault(group => group.Thicknesses.Any(spec => spec.MaterialSpecId == MaterialSpecId))?.Key;

        // The exact mapping (rank 0) and the material + grade's acceptance rule name every catalog
        // material the holds may come from; inventory of each is searched in rank order.
        if (materialKey is null) return;
        var resolved = await acceptance.ResolveAsync(Nest.Material!, Nest.MaterialGrade, ThicknessIn, HttpContext.RequestAborted);
        var ruleKey = OpenNestMaterialKey.ForRule(Nest.Material!, Nest.MaterialGrade);
        HasAcceptanceRule = await db.OpenNestAcceptanceRules.AnyAsync(rule => rule.ExternalKey == ruleKey);
        var specIds = resolved.Specs.Select(spec => spec.MaterialSpecId).ToList();
        var specs = await db.MaterialSpecs.Where(spec => specIds.Contains(spec.MaterialSpecId)).ToDictionaryAsync(spec => spec.MaterialSpecId);
        var ranked = resolved.Specs.Where(spec => specs.ContainsKey(spec.MaterialSpecId))
            .Select(spec => (specs[spec.MaterialSpecId], spec.Rank)).ToList();
        AcceptedSpecs = NestHoldPlanner.Label(ranked);
        PreferredMaterialSpec = ranked.Count == 0 ? null : ranked[0].Item1;
        if (AcceptedSpecs.Count == 0) return;

        var rankById = AcceptedSpecs.ToDictionary(spec => spec.MaterialSpecId, spec => spec.Rank);
        AvailableItems = (await inventory.SearchAsync(new InventoryFilter(
                null, null, null, null, null, null, null, null, AvailableOnly: true, MaterialSpecIds: specIds)))
            .OrderBy(item => rankById[item.MaterialSpecId]).ThenBy(item => item.LocationCode).ThenBy(item => item.PublicItemCode)
            .ToList();
        Plan = BuildReservationPlan();
    }

    /// <summary>The accepted spec an item belongs to, for its rank and substitute label.</summary>
    public NestAcceptedSpec? AcceptedSpecFor(InventoryItemSummary item) =>
        AcceptedSpecs.FirstOrDefault(spec => spec.MaterialSpecId == item.MaterialSpecId);

    public static string RankSource(int rank) => rank == 0 ? "Exact mapping" : $"Rule choice {rank}";

    // Null when OpenNest has no material or thickness to key a mapping on.
    private static string? MaterialKey(OpenNestRecord nest, decimal thicknessIn) =>
        string.IsNullOrWhiteSpace(nest.Material) || thicknessIn <= 0
            ? null
            : OpenNestMaterialKey.For(nest.Material, nest.MaterialGrade, thicknessIn);

    // Without /sheets the units are unknown; OpenNest reads unknown units as inches.
    public static decimal ToInches(decimal thickness, string? units) =>
        string.Equals(units, "millimeters", StringComparison.Ordinal)
            ? Math.Round(thickness / 25.4m, 4, MidpointRounding.AwayFromZero)
            : thickness;

    private ReservationPlan BuildReservationPlan() => NestHoldPlanner.Build(ProgramSheets, AvailableItems, AcceptedSpecs);

    private void SelectFirstShortfall()
    {
        var first = ProgramSheetShortfalls.FirstOrDefault();
        if (first is null) return;
        FoundSheetWidthIn = first.WidthIn;
        FoundSheetLengthIn = first.LengthIn;
        FoundSheetQuantity = first.Quantity;
    }

    private async Task<IActionResult> CreateReservationBatchAsync(Guid id, ReservationPlan plan)
    {
        try
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var requests = NestHoldPlanner.BuildHoldRequests(id, Nest!.Name, plan.Holds);
            var result = await reservations.CreateReservationBatchAsync(Guid.NewGuid(), requests, userId);
            var notices = plan.Notices.Count == 0 ? "" : " " + string.Join(" ", plan.Notices);
            TempData["Message"] = $"Created {result.Count} proposed material hold(s) for nest {Nest!.Name}.{notices}";
            return RedirectToPage(new { id });
        }
        catch (InvalidOperationException ex)
        {
            Error = $"No holds were created: {ex.Message}";
            await LoadAsync(id);
            return Page();
        }
    }
}

public record ProgramSheetRequirement(decimal WidthIn, decimal LengthIn, int Quantity);
public record ProgramSheetShortfall(decimal WidthIn, decimal LengthIn, int Quantity);
public record CatalogMaterialGroup(string Key, string DisplayName, IReadOnlyList<MaterialSpec> Thicknesses);
