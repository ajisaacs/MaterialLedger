using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Closeout;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Authorization;
using MaterialLedger.Web.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Closeout;

/// <summary>What one sheet's block posts back. Nothing shown on the page is read from the form.</summary>
public class NestCutResultInput
{
    public long MaterialReservationId { get; set; }
    public Guid CorrelationId { get; set; }
    public string? RowVersionBase64 { get; set; }
    public ProductionConsumptionOutcome? Outcome { get; set; }
    public List<CloseoutRemnantInput> Remnants { get; set; } = [];
    public string? Notes { get; set; }
}

public sealed record NestCutRecordedDrop(long InventoryItemId, string ItemCode, string Size, string? LocationCode);

/// <summary>A cut result as the ledger stores it. <paramref name="AlreadyRecorded"/>: the form asked to record this sheet, but it had been recorded before.</summary>
public sealed record NestCutRecordedResult(
    ProductionConsumptionOutcome Outcome, string? Notes, IReadOnlyList<NestCutRecordedDrop> Drops, bool AlreadyRecorded);

/// <summary>One sheet of the nest: an open material hold with its inputs, or a hold whose cut result is recorded.</summary>
public sealed class NestCutResultRow
{
    public required NestCutResultInput Input { get; init; }
    public required string ItemCode { get; init; }
    public required string Material { get; init; }
    public required string UsableSize { get; init; }
    public required string SourceLocation { get; init; }
    public required IReadOnlyList<string> ExpectedDrops { get; init; }
    public required string StatusLabel { get; init; }
    public required string StatusCssClass { get; init; }
    public string? Error { get; init; }
    public NestCutRecordedResult? Recorded { get; init; }
    public bool IsRecorded => Recorded is not null;
}

/// <summary>The database-free row logic of the nest cut-result page.</summary>
public static class NestCutResultRows
{
    public const int NotesMaxLength = 1000;

    public static bool CanRecord(ReservationStatus status) =>
        status is ReservationStatus.Approved or ReservationStatus.AwaitingCloseout;

    /// <summary>
    /// The inputs of a sheet nobody has touched yet. Expected drop sizes are prefilled, ready for when the
    /// operator picks the usable-drop outcome, but no outcome is pre-selected: every sheet starts as
    /// "Not recorded yet". This deliberately differs from the single-sheet page, which pre-selects the
    /// usable-drop outcome. Here a pre-selected sheet would count as chosen, and fail for want of a
    /// destination slot, every time the operator records only some of the nest's sheets.
    /// </summary>
    public static NestCutResultInput Prefill(MaterialReservation hold)
    {
        var expected = hold.ExpectedRemnants
            .OrderBy(x => x.Sequence)
            .Select(x => new CloseoutRemnantInput { MeasuredUsableWidthIn = x.WidthIn, MeasuredUsableLengthIn = x.LengthIn })
            .ToList();
        if (expected.Count == 0 && hold.ExpectedRemainderWidthIn is not null && hold.ExpectedRemainderLengthIn is not null)
        {
            expected.Add(new CloseoutRemnantInput
            {
                MeasuredUsableWidthIn = hold.ExpectedRemainderWidthIn,
                MeasuredUsableLengthIn = hold.ExpectedRemainderLengthIn
            });
        }

        return new NestCutResultInput
        {
            MaterialReservationId = hold.MaterialReservationId,
            CorrelationId = Guid.NewGuid(),
            RowVersionBase64 = Convert.ToBase64String(hold.RowVersion),
            Outcome = null,
            Remnants = expected.Count > 0 ? expected : [new()]
        };
    }

    /// <summary>
    /// An open sheet. Everything displayed comes from <paramref name="hold"/>; <paramref name="posted"/>
    /// only contributes what the operator entered, and the row version is always the hold's current one.
    /// </summary>
    public static NestCutResultRow Open(MaterialReservation hold, NestCutResultInput? posted = null, string? error = null)
    {
        var input = Prefill(hold);
        if (posted is not null)
        {
            if (posted.CorrelationId != Guid.Empty)
                input.CorrelationId = posted.CorrelationId;
            input.Outcome = posted.Outcome;
            input.Notes = posted.Notes;
            input.Remnants = posted.Remnants.Count > 0 ? posted.Remnants : [new()];
        }

        return Describe(hold, input, error, recorded: null);
    }

    /// <summary>A sheet whose cut result is in the ledger, described from the ledger's own rows.</summary>
    public static NestCutResultRow Recorded(MaterialReservation hold, ProductionConsumption consumption,
        IEnumerable<MaterialTransaction> dropTransactions, bool alreadyRecorded)
    {
        var drops = dropTransactions
            .Where(x => x.InventoryItem is not null)
            .Select(x => new NestCutRecordedDrop(
                x.InventoryItemId,
                x.InventoryItem!.PublicItemCode,
                Size(x.GeometryWidthInSnapshot ?? x.InventoryItem.UsableWidthIn, x.GeometryLengthInSnapshot ?? x.InventoryItem.UsableLengthIn),
                x.InventoryItem.InventoryLocation?.LocationCode))
            .ToList();
        var input = new NestCutResultInput { MaterialReservationId = hold.MaterialReservationId };
        return Describe(hold, input, error: null,
            new NestCutRecordedResult(consumption.Outcome, consumption.Notes, drops, alreadyRecorded));
    }

    /// <summary>A sheet is recorded only when the operator chose an outcome; the others stay open.</summary>
    public static bool HasOutcome(NestCutResultInput input) => input.Outcome is not null;

    public static bool TryBuildRequest(NestCutResultInput input,
        [NotNullWhen(true)] out CloseoutConsumptionRequest? request, [NotNullWhen(false)] out string? error)
    {
        request = null;
        error = null;
        if (input.Outcome is not { } outcome)
        {
            error = "Choose a cut result for this sheet.";
            return false;
        }

        byte[] rowVersion;
        try
        {
            rowVersion = Convert.FromBase64String(input.RowVersionBase64 ?? string.Empty);
        }
        catch (FormatException)
        {
            error = "This sheet's form data was incomplete. Check the details shown, then record the cut result again.";
            return false;
        }

        // A textarea counts a line break as one character for maxlength but posts it as CRLF.
        var notes = NormalizeNotes(input.Notes);
        if (notes is { Length: > NotesMaxLength })
        {
            error = $"Notes can be at most {NotesMaxLength} characters.";
            return false;
        }

        IReadOnlyList<UsableDropRequest>? drops = null;
        if (outcome == ProductionConsumptionOutcome.UsableDropCreated)
        {
            var entered = input.Remnants
                .Where(x => x.MeasuredUsableWidthIn is not null || x.MeasuredUsableLengthIn is not null || x.DestinationLocationId is not null)
                .ToList();
            if (entered.Count == 0)
            {
                error = "Measure at least one usable drop, or choose a different cut result.";
                return false;
            }
            if (entered.Any(x => x.MeasuredUsableWidthIn is not > 0m || x.MeasuredUsableLengthIn is not > 0m || x.DestinationLocationId is not > 0L))
            {
                error = "Each usable drop needs a measured width and length greater than zero and a destination slot.";
                return false;
            }
            drops = entered
                .Select(x => new UsableDropRequest(x.MeasuredUsableWidthIn!.Value, x.MeasuredUsableLengthIn!.Value, x.DestinationLocationId!.Value))
                .ToList();
        }

        request = new CloseoutConsumptionRequest(input.MaterialReservationId, rowVersion, outcome, null, null, null, notes, drops);
        return true;
    }

    public static string OutcomeLabel(ProductionConsumptionOutcome outcome) => outcome switch
    {
        ProductionConsumptionOutcome.AllConsumed => "Nothing usable remains",
        ProductionConsumptionOutcome.FullSheetReturned => "Full sheet returned",
        ProductionConsumptionOutcome.UsableDropCreated => "Usable rectangular drop remains",
        ProductionConsumptionOutcome.NeedsReview => "Material needs review",
        _ => "Cut result not recognized"
    };

    /// <summary>
    /// The confirmation of one submit: what that submit itself recorded, never what earlier submits did.
    /// Null when it recorded nothing.
    /// </summary>
    public static string? Summary(int recordedNow, int stillOpen)
    {
        if (recordedNow <= 0)
            return null;
        var recorded = recordedNow == 1 ? "Recorded 1 cut result." : $"Recorded {recordedNow} cut results.";
        return stillOpen switch
        {
            <= 0 => $"{recorded} No sheet of this nest is still waiting for a cut result.",
            1 => $"{recorded} 1 sheet is still open.",
            _ => $"{recorded} {stillOpen} sheets are still open."
        };
    }

    /// <summary>Notes as they are stored: line breaks as LF, trimmed, null when blank.</summary>
    public static string? NormalizeNotes(string? notes) =>
        string.IsNullOrWhiteSpace(notes) ? null : notes.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    /// <summary>Why one sheet could not be recorded, in the page's own vocabulary.</summary>
    public static string DescribeFailure(Exception exception) => exception switch
    {
        ReservationConcurrencyException or DbUpdateException =>
            "This material hold was changed by someone else after this page was loaded. Check the details shown, then record the cut result again.",
        OperationConflictException =>
            "This cut result was already submitted with different values. Review it, then record it again.",
        ArgumentException { ParamName: not null } argument => HoldWording(WithoutParameterSuffix(argument)),
        _ => HoldWording(exception.Message)
    };

    public static string Size(decimal? widthIn, decimal? lengthIn) =>
        widthIn is not null && lengthIn is not null ? $"{widthIn:0.###} × {lengthIn:0.###} in" : "Size not recorded";

    private static NestCutResultRow Describe(MaterialReservation hold, NestCutResultInput input, string? error, NestCutRecordedResult? recorded)
    {
        var item = hold.InventoryItem;
        var workflow = ReservationWorkflowDisplay.For(hold.Status);
        return new NestCutResultRow
        {
            Input = input,
            ItemCode = item?.PublicItemCode ?? "Item not found",
            Material = item?.MaterialSpec?.DisplayName ?? "Material not recorded",
            UsableSize = Size(item?.UsableWidthIn, item?.UsableLengthIn),
            SourceLocation = item?.InventoryLocation?.LocationCode ?? "Location not recorded",
            ExpectedDrops = DescribeExpectedDrops(hold),
            StatusLabel = workflow.Label,
            StatusCssClass = workflow.CssClass,
            Error = error,
            Recorded = recorded
        };
    }

    private static List<string> DescribeExpectedDrops(MaterialReservation hold)
    {
        var drops = hold.ExpectedRemnants
            .OrderBy(x => x.Sequence)
            .Select(x => $"{Size(x.WidthIn, x.LengthIn)} ({x.SourceType})")
            .ToList();
        if (drops.Count == 0 && hold.ExpectedRemainderWidthIn is not null && hold.ExpectedRemainderLengthIn is not null)
        {
            var size = Size(hold.ExpectedRemainderWidthIn, hold.ExpectedRemainderLengthIn);
            drops.Add(hold.ExpectedRemainderSourceType is { } source ? $"{size} ({source})" : size);
        }
        return drops;
    }

    private static string WithoutParameterSuffix(ArgumentException exception)
    {
        var suffix = exception.Message.LastIndexOf(" (Parameter '", StringComparison.Ordinal);
        return suffix > 0 ? exception.Message[..suffix] : exception.Message;
    }

    // The cut-result service words its messages around the entity name; operators know it as a material hold.
    private static string HoldWording(string message) => message
        .Replace("Reservation", "Material hold", StringComparison.Ordinal)
        .Replace("reservation", "material hold", StringComparison.Ordinal)
        .Replace("closed out", "given a cut result", StringComparison.Ordinal);
}

/// <summary>Records the cut result of every sheet of one OpenNest nest in a single form.</summary>
[Authorize(Policy = MaterialLedgerPolicies.RequireOperatorOrManager)]
public class NestModel(MaterialLedgerDbContext db, ICloseoutService closeout) : PageModel
{
    private static readonly InventoryLocationType[] DestinationChoiceTypes =
    [
        InventoryLocationType.Shelf, InventoryLocationType.Bay, InventoryLocationType.Staging
    ];

    /// <summary>The posted sheets. Matched to the nest's holds by id; never used for display.</summary>
    [BindProperty] public List<NestCutResultInput> Rows { get; set; } = [];

    public Guid NestId { get; private set; }
    public string? NestName { get; private set; }
    public IReadOnlyList<NestCutResultRow> Sheets { get; private set; } = [];
    public List<InventoryLocation> DestinationChoices { get; private set; } = [];
    public int AwaitingApprovalCount { get; private set; }
    public int NoLongerOpenCount { get; private set; }
    public string? Confirmation { get; private set; }
    public string? Error { get; private set; }
    public int OpenCount => Sheets.Count(x => !x.IsRecorded);
    public bool AllRecorded => Sheets.Count > 0 && OpenCount == 0;

    public async Task<IActionResult> OnGetAsync([FromRoute] Guid nestId)
    {
        NestId = nestId;
        Sheets = (await LoadOpenHoldsAsync()).Select(hold => NestCutResultRows.Open(hold)).ToList();
        await LoadContextAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromRoute] Guid nestId)
    {
        NestId = nestId;
        var posted = new Dictionary<long, NestCutResultInput>();
        foreach (var row in Rows)
            posted.TryAdd(row.MaterialReservationId, row);

        var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        var errors = new Dictionary<long, string>();
        var recordedNow = new HashSet<long>();

        // Only holds the database says are open holds of this nest are ever sent to the service.
        foreach (var hold in await LoadOpenHoldsAsync())
        {
            var id = hold.MaterialReservationId;
            if (!posted.TryGetValue(id, out var input) || !NestCutResultRows.HasOutcome(input))
                continue;
            if (input.CorrelationId == Guid.Empty)
                input.CorrelationId = Guid.NewGuid();
            if (!NestCutResultRows.TryBuildRequest(input, out var request, out var invalid))
            {
                errors[id] = invalid;
                continue;
            }

            try
            {
                await closeout.CloseoutConsumptionAsync(input.CorrelationId, request, userId);
                recordedNow.Add(id);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException
                or ReservationConcurrencyException or OperationConflictException or DbUpdateException)
            {
                errors[id] = NestCutResultRows.DescribeFailure(ex);
                if (ex is OperationConflictException)
                    input.CorrelationId = Guid.NewGuid();
            }
            finally
            {
                // A failed attempt can leave half-applied entities tracked; the next sheet's save must not pick them up.
                db.ChangeTracker.Clear();
            }
        }

        // Reload, so every row shows the ledger's current state and carries the current row version.
        var open = await LoadOpenHoldsAsync();
        var openIds = open.Select(x => x.MaterialReservationId).ToHashSet();
        var recorded = await LoadRecordedAsync(posted.Keys.Where(id => !openIds.Contains(id)).ToList(), posted, recordedNow);

        Sheets = open
            .Select(hold => NestCutResultRows.Open(hold,
                posted.GetValueOrDefault(hold.MaterialReservationId), errors.GetValueOrDefault(hold.MaterialReservationId)))
            .Concat(recorded)
            .OrderBy(x => x.Input.MaterialReservationId)
            .ToList();

        var recordedIds = recorded.Select(x => x.Input.MaterialReservationId).ToHashSet();
        NoLongerOpenCount = posted.Values.Count(x => NestCutResultRows.HasOutcome(x)
            && !openIds.Contains(x.MaterialReservationId) && !recordedIds.Contains(x.MaterialReservationId));
        Confirmation = NestCutResultRows.Summary(recordedIds.Count(recordedNow.Contains), OpenCount);

        var failed = Sheets.Count(x => x.Error is not null);
        if (failed > 0)
            Error = failed == 1
                ? "1 cut result could not be recorded. See the sheet marked below."
                : $"{failed} cut results could not be recorded. See the sheets marked below.";
        else if (!posted.Values.Any(NestCutResultRows.HasOutcome))
            Error = "Choose a cut result for at least one sheet, then record the cut results.";

        await LoadContextAsync();
        return Page();
    }

    private Task<List<MaterialReservation>> LoadOpenHoldsAsync() => HoldsOfThisNest()
        .Where(x => x.Status == ReservationStatus.Approved || x.Status == ReservationStatus.AwaitingCloseout)
        .OrderBy(x => x.MaterialReservationId)
        .ToListAsync();

    /// <summary>
    /// Posted sheets that are no longer open: those of this nest with a cut result in the ledger come
    /// back as recorded rows, built from the ledger. Anything else that was posted is dropped.
    /// </summary>
    private async Task<List<NestCutResultRow>> LoadRecordedAsync(
        List<long> holdIds, Dictionary<long, NestCutResultInput> posted, HashSet<long> recordedNow)
    {
        if (holdIds.Count == 0)
            return [];

        var holds = await HoldsOfThisNest().Where(x => holdIds.Contains(x.MaterialReservationId)).ToListAsync();
        var ids = holds.Select(x => x.MaterialReservationId).ToList();
        var consumptions = await db.ProductionConsumptions.AsNoTracking()
            .Where(x => ids.Contains(x.MaterialReservationId))
            .OrderBy(x => x.ProductionConsumptionId)
            .ToListAsync();
        var dropTransactions = await db.MaterialTransactions.AsNoTracking()
            .Include(x => x.InventoryItem)!.ThenInclude(x => x!.InventoryLocation)
            .Where(x => x.TransactionType == MaterialTransactionType.RemnantCreated
                && x.MaterialReservationId != null && ids.Contains(x.MaterialReservationId.Value))
            .OrderBy(x => x.MaterialTransactionId)
            .ToListAsync();

        var rows = new List<NestCutResultRow>();
        foreach (var hold in holds)
        {
            var id = hold.MaterialReservationId;
            var consumption = consumptions.LastOrDefault(x => x.MaterialReservationId == id);
            if (consumption is null || NestCutResultRows.CanRecord(hold.Status))
                continue;
            var alreadyRecorded = !recordedNow.Contains(id) && NestCutResultRows.HasOutcome(posted[id]);
            rows.Add(NestCutResultRows.Recorded(hold, consumption,
                dropTransactions.Where(x => x.MaterialReservationId == id), alreadyRecorded));
        }
        return rows;
    }

    private IQueryable<MaterialReservation> HoldsOfThisNest() => db.MaterialReservations.AsNoTracking()
        .Include(x => x.InventoryItem)!.ThenInclude(x => x!.MaterialSpec)
        .Include(x => x.InventoryItem)!.ThenInclude(x => x!.InventoryLocation)
        .Include(x => x.ExpectedRemnants)
        .Where(x => x.OpenNestNestId == NestId);

    private async Task LoadContextAsync()
    {
        // The nest name is the holds' own snapshot; this page never asks OpenNest.
        NestName = await db.MaterialReservations.AsNoTracking()
            .Where(x => x.OpenNestNestId == NestId && x.NestName != null && x.NestName != "")
            .OrderByDescending(x => x.MaterialReservationId)
            .Select(x => x.NestName)
            .FirstOrDefaultAsync();
        AwaitingApprovalCount = await db.MaterialReservations
            .CountAsync(x => x.OpenNestNestId == NestId && x.Status == ReservationStatus.Proposed);
        DestinationChoices = await db.InventoryLocations.AsNoTracking()
            .Where(x => x.IsActive && DestinationChoiceTypes.Contains(x.LocationType))
            .OrderBy(x => x.LocationCode)
            .ToListAsync();
    }
}
