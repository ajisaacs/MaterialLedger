using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Census;
using MaterialLedger.Data.Idempotency;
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
    // Posted only by the "Approve all holds" form: each proposed hold as the page rendered it.
    [BindProperty] public List<NestHoldApprovalInput> HoldApprovals { get; set; } = [];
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
    /// which the record reports (or, from an older server, only <c>/sheets</c>), so a
    /// millimeter nest converts here before any mapping key, acceptance rule or display uses it.
    /// </summary>
    public decimal ThicknessIn { get; private set; }
    public IReadOnlyList<NestSheetSlot> ProgramSheets { get; private set; } = [];
    public IReadOnlyList<ProgramSheetRequirement> ProgramSheetRequirements { get; private set; } = [];
    public ReservationPlan Plan { get; private set; } = new([], [], []);
    public IReadOnlyList<ProgramSheetShortfall> ProgramSheetShortfalls { get; private set; } = [];
    /// <summary>This nest's open holds (proposed, approved, or cut and waiting for a cut result).</summary>
    public IReadOnlyList<MaterialReservation> ProgramReservations { get; private set; } = [];
    public IReadOnlyList<MaterialReservation> ProposedHolds =>
        ProgramReservations.Where(hold => hold.Status == ReservationStatus.Proposed).ToList();
    /// <summary>This nest's holds that were closed with a cut result recorded (consumed, returned, or needing review).</summary>
    public int CutResultHoldCount { get; private set; }
    /// <summary>
    /// The plan of what "Reserve all program sheets" would hold. Shown while the nest has no open
    /// hold, so it shows again once every hold is closed; <see cref="ReserveAgainReason"/> then
    /// makes the button ask first.
    /// </summary>
    public bool ShowHoldPlan => AcceptedSpecs.Count > 0 && ProgramSheets.Count > 0 && ProgramReservations.Count == 0;
    /// <summary>
    /// Why holding this nest's sheets would be a repeat: it already has open holds or holds with a
    /// cut result, or OpenNest marks it cut. Null for a nest that was never held and is not cut.
    /// </summary>
    public string? ReserveAgainReason =>
        ReserveAgainReasonFor(ProgramReservations.Count + CutResultHoldCount, CutResultHoldCount, AlreadyCut);
    /// <summary>The confirm prompt of "Reserve all program sheets"; null when it must not ask.</summary>
    public string? ReserveAgainPrompt => ReserveAgainReason is { } reason ? $"{reason} Hold sheets for it again?" : null;
    /// <summary>The same warning as text beside the button, for when no script runs.</summary>
    public string? ReserveAgainNote => ReserveAgainReason is { } reason ? $"{reason} Reserving again holds another set of sheets." : null;
    public bool CanApproveHolds => User.IsInRole("Programmer") || User.IsInRole("Manager");
    public bool CanRecordCutResults => User.IsInRole("Operator") || User.IsInRole("Manager");
    public bool ShowApproveAllHolds => CanApproveHolds && ProgramReservations.Any(hold => hold.Status == ReservationStatus.Proposed);
    public bool ShowRecordCutResults => CanRecordCutResults && ProgramReservations.Any(hold => AwaitsCutResult(hold.Status));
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

    /// <summary>
    /// Approves every proposed hold of this nest as the page rendered it, or none of them. Only this
    /// nest's open holds are accepted; the service rejects a hold that changed since the page loaded
    /// or is no longer proposed, and replays a repeated submission of the same form.
    /// </summary>
    public async Task<IActionResult> OnPostApproveAllHoldsAsync(Guid id)
    {
        if (!User.IsInRole("Programmer") && !User.IsInRole("Manager")) return Forbid();
        await LoadAsync(id);
        if (Nest is null) return Error is null ? NotFound() : Page();

        if (HoldApprovals.Count == 0)
        {
            Error = "No holds were approved: no material holds were submitted for approval.";
            return Page();
        }
        var nestHoldIds = ProgramReservations.Select(hold => hold.MaterialReservationId).ToHashSet();
        if (HoldApprovals.Any(approval => !nestHoldIds.Contains(approval.MaterialReservationId)))
        {
            Error = "No holds were approved: a submitted material hold is not an open hold of this nest. Check the holds below and try again.";
            return Page();
        }

        try
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var approvals = HoldApprovals
                .Select(approval => new ApproveReservationRequest(approval.MaterialReservationId, Convert.FromBase64String(approval.RowVersionBase64 ?? "")))
                .ToList();
            var result = await reservations.ApproveReservationBatchAsync(CorrelationId, approvals, userId);
            TempData["Message"] = $"Approved {result.Count} hold{(result.Count == 1 ? "" : "s")} for nest {Nest.Name} — ready for cutting.";
            return RedirectToPage(new { id });
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ReservationBalanceException
            or ReservationConcurrencyException or OperationConflictException or DbUpdateException)
        {
            var reason = ex is DbUpdateException
                ? "A material hold was changed by someone else. Check the holds below and try again."
                : ex.Message;
            await LoadAsync(id);
            Error = $"No holds were approved: {reason}";
            return Page();
        }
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
        ThicknessIn = ToInches(Nest.Thickness, Nest.Units ?? SheetUnits);
        ProgramSheets = NestHoldPlanner.Slots(sheets);
        ProgramSheetRequirements = NestHoldPlanner.Requirements(ProgramSheets);

        // Read-only and untracked: a later load in the same request (after an approval is refused)
        // shows what the database holds, and the approval service compares against current rows.
        ProgramReservations = await db.MaterialReservations
            .AsNoTracking()
            .Include(reservation => reservation.InventoryItem)!.ThenInclude(item => item!.MaterialSpec)
            .Include(reservation => reservation.InventoryItem)!.ThenInclude(item => item!.InventoryLocation)
            .Where(reservation => reservation.OpenNestNestId == id
                && (reservation.Status == ReservationStatus.Proposed
                    || reservation.Status == ReservationStatus.Approved
                    || reservation.Status == ReservationStatus.AwaitingCloseout))
            .OrderByDescending(reservation => reservation.CreatedAtUtc)
            .ThenByDescending(reservation => reservation.MaterialReservationId)
            .ToListAsync();
        CutResultHoldCount = await db.MaterialReservations.CountAsync(reservation => reservation.OpenNestNestId == id
            && (reservation.Status == ReservationStatus.ClosedConsumed
                || reservation.Status == ReservationStatus.ClosedReturned
                || reservation.Status == ReservationStatus.Exception));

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

    /// <param name="holdCount">The nest's open holds plus its holds with a cut result.</param>
    public static string? ReserveAgainReasonFor(int holdCount, int withCutResult, bool alreadyCut)
    {
        if (holdCount == 0) return alreadyCut ? "OpenNest marks this nest Has Been Cut." : null;
        var holds = $"This nest already has {holdCount} material hold{(holdCount == 1 ? "" : "s")}";
        if (withCutResult > 0) holds += $" ({withCutResult} with a cut result recorded)";
        return alreadyCut ? $"{holds}, and OpenNest marks it Has Been Cut." : $"{holds}.";
    }

    public static bool AwaitsCutResult(ReservationStatus status) =>
        status is ReservationStatus.Approved or ReservationStatus.AwaitingCloseout;

    /// <summary>The one action a hold offers this user on the nest page.</summary>
    public NestHoldAction HoldActionFor(MaterialReservation hold) => HoldAction(hold.Status, CanApproveHolds, CanRecordCutResults);

    public static NestHoldAction HoldAction(ReservationStatus status, bool canApprove, bool canRecordCutResult) => status switch
    {
        ReservationStatus.Proposed when canApprove => new("Review approval", "/Reservations/Details", true),
        _ when AwaitsCutResult(status) && canRecordCutResult => new("Record cut result", "/Closeout/Details", true),
        _ => new("View hold", "/Reservations/Details", false),
    };

    // Null when OpenNest has no material or thickness to key a mapping on.
    private static string? MaterialKey(OpenNestRecord nest, decimal thicknessIn) =>
        string.IsNullOrWhiteSpace(nest.Material) || thicknessIn <= 0
            ? null
            : OpenNestMaterialKey.For(nest.Material, nest.MaterialGrade, thicknessIn);

    // With no units reported anywhere, OpenNest reads the nest as inches.
    public static decimal ToInches(decimal thickness, string? units) => OpenNestUnits.ThicknessToInches(thickness, units);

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
            TempData["Message"] = $"Held {result.Count} sheet{(result.Count == 1 ? "" : "s")} for nest {Nest!.Name}, ready for cutting.{notices}";
            return RedirectToPage(new { id });
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException)
        {
            db.ChangeTracker.Clear();
            Error = $"No holds were created: {(ex is DbUpdateException ? "someone else changed one of these sheets. Check the plan and try again." : ex.Message)}";
            await LoadAsync(id);
            return Page();
        }
    }
}

public record ProgramSheetRequirement(decimal WidthIn, decimal LengthIn, int Quantity);
public record ProgramSheetShortfall(decimal WidthIn, decimal LengthIn, int Quantity);
public record CatalogMaterialGroup(string Key, string DisplayName, IReadOnlyList<MaterialSpec> Thicknesses);

/// <summary>One proposed hold as "Approve all holds" posts it: its id and the row version the page showed.</summary>
public class NestHoldApprovalInput
{
    public long MaterialReservationId { get; set; }
    public string? RowVersionBase64 { get; set; }
}

/// <summary>A hold's single action on the nest page. <paramref name="IsTask"/>: the user's own next step, not just a view.</summary>
public sealed record NestHoldAction(string Label, string Page, bool IsTask);
