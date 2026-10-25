using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Services;

namespace MaterialLedger.Web.Pages.Nests;

/// <summary>
/// A catalog material the nest may be cut from, in rank order (0 is the exact mapping, rule entries
/// start at 1). <see cref="SubstituteLabel"/> is set when its family, grade or finish differs from
/// the preferred spec's, for example "A1011 P&amp;O for HR".
/// </summary>
public sealed record NestAcceptedSpec(long MaterialSpecId, int Rank, string DisplayName, string? SubstituteLabel);

/// <summary>
/// One physical sheet the nest cuts. <see cref="StockItemCode"/> is the ledger item OpenNest nested
/// it on, when known; <see cref="PlateIndex"/> and <see cref="ExpectedRemnant"/> come from the plate.
/// </summary>
public sealed record NestSheetSlot(decimal WidthIn, decimal LengthIn, int? PlateIndex, string? StockItemCode, OpenNestExpectedRemnant? ExpectedRemnant);

/// <summary>One hold the plan will create, for one sheet.</summary>
public sealed record NestPlannedHold(
    NestSheetSlot Sheet,
    long InventoryItemId,
    string ItemCode,
    string LocationCode,
    decimal ItemWidthIn,
    decimal ItemLengthIn,
    string MaterialSpecDisplayName,
    int Rank,
    string? SubstituteLabel,
    bool HeldByCode);

public sealed record ReservationPlan(IReadOnlyList<NestPlannedHold> Holds, IReadOnlyList<ProgramSheetShortfall> Shortfalls, IReadOnlyList<string> Notices)
{
    public IReadOnlyList<long> ItemIds => Holds.Select(hold => hold.InventoryItemId).ToList();
}

/// <summary>
/// Picks one available inventory item per nest sheet. A sheet OpenNest nested on a ledger item holds
/// that exact item while it is still available, of an accepted spec and at least the plate's size;
/// otherwise it falls back to an uncoded sheet and the plan says why. Uncoded sheets take an item of
/// exactly their size, best rank first, then by location and item code.
/// </summary>
public static class NestHoldPlanner
{
    /// <summary>
    /// The nest's physical sheets: one per plate copy when OpenNest reports plates, otherwise one per
    /// sheet of each grouped size (an older OpenNest.Server), uncoded and without expected drops.
    /// </summary>
    public static IReadOnlyList<NestSheetSlot> Slots(OpenNestSheets? sheets)
    {
        if (sheets is null) return [];
        if (sheets.Plates.Count > 0)
        {
            return sheets.Plates
                .Where(plate => plate.Width > 0 && plate.Length > 0 && plate.Quantity > 0)
                .OrderBy(plate => plate.Index)
                .SelectMany(plate => Enumerable.Range(0, plate.Quantity).Select(sheet => new NestSheetSlot(
                    Math.Min(plate.Width, plate.Length), Math.Max(plate.Width, plate.Length), plate.Index,
                    sheet < plate.StockItemCodes.Count ? plate.StockItemCodes[sheet] : null,
                    plate.ExpectedRemnant)))
                .ToList();
        }

        return sheets.Sheets
            .Where(sheet => sheet.Width > 0 && sheet.Length > 0 && sheet.Quantity > 0)
            .SelectMany(sheet => Enumerable.Repeat(
                new NestSheetSlot(Math.Min(sheet.Width, sheet.Length), Math.Max(sheet.Width, sheet.Length), null, null, null), sheet.Quantity))
            .ToList();
    }

    public static IReadOnlyList<ProgramSheetRequirement> Requirements(IReadOnlyList<NestSheetSlot> slots) =>
        slots.GroupBy(slot => new { slot.WidthIn, slot.LengthIn })
            .Select(group => new ProgramSheetRequirement(group.Key.WidthIn, group.Key.LengthIn, group.Count()))
            .OrderBy(requirement => requirement.WidthIn).ThenBy(requirement => requirement.LengthIn).ToList();

    /// <param name="items">Available items; any whose spec is not in <paramref name="accepted"/> is ignored.</param>
    public static ReservationPlan Build(IReadOnlyList<NestSheetSlot> slots, IReadOnlyList<InventoryItemSummary> items, IReadOnlyList<NestAcceptedSpec> accepted)
    {
        var specs = accepted.GroupBy(spec => spec.MaterialSpecId).ToDictionary(group => group.Key, group => group.MinBy(spec => spec.Rank)!);
        var candidates = items
            .Where(item => specs.ContainsKey(item.MaterialSpecId) && item.AvailableQuantity >= 1)
            .Select(item => new Candidate(item, specs[item.MaterialSpecId]))
            .OrderBy(candidate => candidate.Spec.Rank).ThenBy(candidate => candidate.Item.LocationCode).ThenBy(candidate => candidate.Item.PublicItemCode)
            .ToList();
        var byCode = candidates
            .GroupBy(candidate => candidate.Item.PublicItemCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var remaining = candidates.ToDictionary(candidate => candidate.Item.InventoryItemId, candidate => decimal.ToInt32(decimal.Floor(candidate.Item.AvailableQuantity)));

        var held = new NestPlannedHold?[slots.Count];
        var fallbackReasons = new Dictionary<int, string>();

        // Coded sheets first, so an uncoded sheet never takes the item another sheet was nested on.
        for (var index = 0; index < slots.Count; index++)
        {
            var slot = slots[index];
            if (slot.StockItemCode is null) continue;
            if (!byCode.TryGetValue(slot.StockItemCode, out var candidate) || remaining[candidate.Item.InventoryItemId] < 1)
            {
                fallbackReasons[index] = $"{slot.StockItemCode} is no longer available";
                continue;
            }
            if (!candidate.Fits(slot))
            {
                fallbackReasons[index] = $"{slot.StockItemCode} is now {Size(candidate.WidthIn, candidate.LengthIn)}, smaller than this sheet";
                continue;
            }
            held[index] = Hold(slot, candidate, heldByCode: true);
            remaining[candidate.Item.InventoryItemId]--;
        }

        for (var index = 0; index < slots.Count; index++)
        {
            if (held[index] is not null) continue;
            var slot = slots[index];
            var candidate = candidates.FirstOrDefault(c => remaining[c.Item.InventoryItemId] > 0 && c.WidthIn == slot.WidthIn && c.LengthIn == slot.LengthIn);
            if (candidate is null) continue;
            held[index] = Hold(slot, candidate, heldByCode: false);
            remaining[candidate.Item.InventoryItemId]--;
        }

        var notices = fallbackReasons.OrderBy(pair => pair.Key).Select(pair => held[pair.Key] is { } hold
                ? $"{pair.Value}, matched another {Size(slots[pair.Key].WidthIn, slots[pair.Key].LengthIn)} ({hold.ItemCode})."
                : $"{pair.Value}, and no other {Size(slots[pair.Key].WidthIn, slots[pair.Key].LengthIn)} sheet is free.")
            .ToList();
        var shortfalls = slots.Where((_, index) => held[index] is null)
            .GroupBy(slot => new { slot.WidthIn, slot.LengthIn })
            .Select(group => new ProgramSheetShortfall(group.Key.WidthIn, group.Key.LengthIn, group.Count()))
            .OrderBy(shortfall => shortfall.WidthIn).ThenBy(shortfall => shortfall.LengthIn).ToList();
        return new ReservationPlan(held.Where(hold => hold is not null).Select(hold => hold!).ToList(), shortfalls, notices);
    }

    /// <summary>One hold per planned sheet, each pointing at the OpenNest nest by id with its name as a display snapshot.</summary>
    public static IReadOnlyList<CreateReservationRequest> BuildHoldRequests(Guid nestId, string? nestName, IReadOnlyList<NestPlannedHold> holds) =>
        holds.Select(hold => new CreateReservationRequest(hold.InventoryItemId, null, null, null, null, null, null, null, null,
            ExpectedRemnants: hold.Sheet.ExpectedRemnant is { } remnant
                ? [new ExpectedRemnantRequest(remnant.Width, remnant.Length, ExpectedRemainderSource.OpenNest)]
                : null,
            OpenNestNestId: nestId, NestName: nestName)).ToList();

    /// <summary>
    /// Labels each accepted spec whose family, grade or finish differs from the preferred (first)
    /// spec's: "A1011 P&amp;O for HR", naming the family too when it differs.
    /// </summary>
    public static IReadOnlyList<NestAcceptedSpec> Label(IReadOnlyList<(MaterialSpec Spec, int Rank)> accepted)
    {
        var preferred = accepted.FirstOrDefault().Spec;
        return accepted.Select(entry =>
        {
            var spec = entry.Spec;
            string? label = null;
            if (preferred is not null && !SameMaterial(spec, preferred))
            {
                var sameFamily = string.Equals(spec.MaterialFamily.Trim(), preferred.MaterialFamily.Trim(), StringComparison.OrdinalIgnoreCase);
                var substitute = Describe(spec, includeFamily: !sameFamily);
                var original = Describe(preferred, includeFamily: !sameFamily);
                label = substitute.Length == 0 || original.Length == 0
                    ? $"{Describe(spec, includeFamily: true)} for {Describe(preferred, includeFamily: true)}"
                    : $"{substitute} for {original}";
            }
            return new NestAcceptedSpec(spec.MaterialSpecId, entry.Rank, spec.DisplayName, label);
        }).ToList();
    }

    private static bool SameMaterial(MaterialSpec a, MaterialSpec b) =>
        string.Equals(a.MaterialFamily?.Trim(), b.MaterialFamily?.Trim(), StringComparison.OrdinalIgnoreCase)
        && string.Equals(Blank(a.Grade), Blank(b.Grade), StringComparison.OrdinalIgnoreCase)
        && string.Equals(Blank(a.Finish), Blank(b.Finish), StringComparison.OrdinalIgnoreCase);

    private static string Blank(string? value) => string.IsNullOrWhiteSpace(value) ? "" : value.Trim();

    private static string Describe(MaterialSpec spec, bool includeFamily) =>
        string.Join(" ", new[] { includeFamily ? spec.MaterialFamily : null, spec.Grade, spec.Finish }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.Trim()));

    public static string Size(decimal widthIn, decimal lengthIn) => $"{widthIn:0.###} × {lengthIn:0.###}";

    private static NestPlannedHold Hold(NestSheetSlot slot, Candidate candidate, bool heldByCode) => new(
        slot, candidate.Item.InventoryItemId, candidate.Item.PublicItemCode, candidate.Item.LocationCode,
        candidate.WidthIn, candidate.LengthIn, candidate.Item.MaterialSpecDisplayName,
        candidate.Spec.Rank, candidate.Spec.SubstituteLabel, heldByCode);

    private sealed record Candidate(InventoryItemSummary Item, NestAcceptedSpec Spec)
    {
        // Usable sizes are compared short side to short side, as OpenNest reports its plates.
        public decimal WidthIn => Math.Min(Item.UsableWidthIn ?? 0, Item.UsableLengthIn ?? 0);
        public decimal LengthIn => Math.Max(Item.UsableWidthIn ?? 0, Item.UsableLengthIn ?? 0);
        public bool Fits(NestSheetSlot slot) => WidthIn >= slot.WidthIn && LengthIn >= slot.LengthIn;
    }
}
