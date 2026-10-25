using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Web.Pages.Nests;
using MaterialLedger.Web.Services;
using Xunit;

namespace MaterialLedger.Tests;

public sealed class NestHoldPlannerTests
{
    private static readonly NestAcceptedSpec Hr = new(21, 1, "Steel HR 1/4", null);
    private static readonly NestAcceptedSpec Po = new(22, 2, "Steel A1011 P&O 1/4", "A1011 P&O for HR");
    private static readonly OpenNestExpectedRemnant Cutoff = new() { Width = 10, Length = 30, Source = "cutoff" };

    [Fact]
    public void Slots_fall_back_to_grouped_sheets_when_OpenNest_reports_no_plates()
    {
        var slots = NestHoldPlanner.Slots(new OpenNestSheets
        {
            Sheets = [new OpenNestSheetSize { Width = 48, Length = 96, Quantity = 2 }, new OpenNestSheetSize { Width = 60, Length = 120, Quantity = 0 }],
        });

        Assert.Equal(2, slots.Count);
        Assert.All(slots, slot => Assert.Equal(new NestSheetSlot(48, 96, null, null, null), slot));
    }

    [Fact]
    public void Slots_expand_each_plate_by_quantity_and_leave_sheets_past_the_codes_uncoded()
    {
        var slots = NestHoldPlanner.Slots(new OpenNestSheets
        {
            Sheets = [new OpenNestSheetSize { Width = 30, Length = 52.5m, Quantity = 3 }],
            Plates = [new OpenNestPlate { Index = 0, Width = 30, Length = 52.5m, Quantity = 3, StockItemCodes = ["DROP-1182", null], ExpectedRemnant = Cutoff }],
        });

        Assert.Equal(["DROP-1182", null, null], slots.Select(slot => slot.StockItemCode));
        Assert.All(slots, slot => { Assert.Equal(0, slot.PlateIndex); Assert.Same(Cutoff, slot.ExpectedRemnant); });
    }

    [Fact]
    public void Build_searches_accepted_specs_in_rank_order_and_labels_substitutes()
    {
        var slots = Uncoded(48, 96, count: 3);
        var items = new[]
        {
            Item(1, "A-PO", Po, 48, 96, location: "A-1"),
            Item(2, "Z-HR", Hr, 96, 48, location: "Z-9"),
            Item(3, "B-PO", Po, 48, 96, location: "B-1"),
            Item(4, "OTHER", new NestAcceptedSpec(99, 0, "Not accepted", null), 48, 96, location: "A-0"),
        };

        var plan = NestHoldPlanner.Build(slots, items, [Hr, Po]);

        Assert.Equal(["Z-HR", "A-PO", "B-PO"], plan.Holds.Select(hold => hold.ItemCode));
        Assert.Equal([null, "A1011 P&O for HR", "A1011 P&O for HR"], plan.Holds.Select(hold => hold.SubstituteLabel));
        Assert.Empty(plan.Shortfalls);
    }

    [Fact]
    public void Build_holds_a_coded_item_exactly_even_when_a_better_ranked_match_exists()
    {
        var slots = new[] { new NestSheetSlot(30, 52.5m, 0, "drop-1182", Cutoff) };
        var items = new[] { Item(1, "HR-FIRST", Hr, 30, 52.5m, location: "A-1"), Item(2, "DROP-1182", Po, 31, 60, location: "Z-9") };

        var plan = NestHoldPlanner.Build(slots, items, [Hr, Po]);

        var hold = Assert.Single(plan.Holds);
        Assert.Equal(("DROP-1182", true), (hold.ItemCode, hold.HeldByCode));
        Assert.Empty(plan.Notices);
    }

    [Fact]
    public void Build_treats_an_unavailable_coded_item_as_uncoded_and_says_so()
    {
        var slots = new[] { new NestSheetSlot(30, 52.5m, 0, "DROP-1182", null), new NestSheetSlot(30, 52.5m, 0, "DROP-7", null) };
        var items = new[] { Item(1, "DROP-2", Hr, 30, 52.5m) };

        var plan = NestHoldPlanner.Build(slots, items, [Hr]);

        Assert.Equal(["DROP-2"], plan.Holds.Select(hold => hold.ItemCode));
        Assert.False(plan.Holds[0].HeldByCode);
        Assert.Equal(
        [
            "DROP-1182 is no longer available, matched another 30 × 52.5 (DROP-2).",
            "DROP-7 is no longer available, and no other 30 × 52.5 sheet is free.",
        ], plan.Notices);
        Assert.Equal([new ProgramSheetShortfall(30, 52.5m, 1)], plan.Shortfalls);
    }

    [Fact]
    public void Build_falls_back_when_a_coded_item_is_now_smaller_than_the_sheet()
    {
        var slots = new[] { new NestSheetSlot(30, 52.5m, 0, "DROP-1182", null) };
        var items = new[] { Item(1, "DROP-1182", Hr, 20, 52.5m), Item(2, "DROP-2", Hr, 30, 52.5m) };

        var plan = NestHoldPlanner.Build(slots, items, [Hr]);

        Assert.Equal("DROP-2", Assert.Single(plan.Holds).ItemCode);
        Assert.Equal("DROP-1182 is now 20 × 52.5, smaller than this sheet, matched another 30 × 52.5 (DROP-2).", Assert.Single(plan.Notices));
    }

    [Fact]
    public void Build_matches_the_uncoded_sheets_of_a_partially_coded_plate_without_taking_the_coded_item()
    {
        // Plate order puts the uncoded sheet first; the coded item must still go to its own sheet.
        var slots = new[]
        {
            new NestSheetSlot(48, 96, 0, null, null),
            new NestSheetSlot(48, 96, 1, "SHEET-B", null),
            new NestSheetSlot(48, 96, 1, null, null),
        };
        var items = new[] { Item(1, "SHEET-B", Hr, 48, 96, location: "A-1"), Item(2, "SHEET-C", Hr, 48, 96, location: "B-1", available: 2) };

        var plan = NestHoldPlanner.Build(slots, items, [Hr]);

        Assert.Equal([("SHEET-C", false), ("SHEET-B", true), ("SHEET-C", false)], plan.Holds.Select(hold => (hold.ItemCode, hold.HeldByCode)));
        Assert.Empty(plan.Shortfalls);
    }

    [Fact]
    public void Build_lets_a_bundle_code_cover_only_as_many_sheets_as_it_has_free()
    {
        var slots = new[] { new NestSheetSlot(48, 96, 0, "BUNDLE", null), new NestSheetSlot(48, 96, 0, "BUNDLE", null), new NestSheetSlot(48, 96, 0, "BUNDLE", null) };
        var items = new[] { Item(1, "BUNDLE", Hr, 48, 96, available: 2) };

        var plan = NestHoldPlanner.Build(slots, items, [Hr]);

        Assert.Equal([1L, 1L], plan.ItemIds);
        Assert.Equal([new ProgramSheetShortfall(48, 96, 1)], plan.Shortfalls);
        Assert.Equal("BUNDLE is no longer available, and no other 48 × 96 sheet is free.", Assert.Single(plan.Notices));
    }

    [Fact]
    public void Hold_requests_copy_the_plate_expected_remnant_as_an_OpenNest_drop()
    {
        var nestId = Guid.NewGuid();
        var plan = NestHoldPlanner.Build(
            [new NestSheetSlot(30, 52.5m, 0, null, Cutoff), new NestSheetSlot(48, 96, 1, null, null)],
            [Item(1, "DROP-2", Hr, 30, 52.5m), Item(2, "SHEET", Hr, 48, 96)], [Hr]);

        var requests = NestHoldPlanner.BuildHoldRequests(nestId, "N-1001", plan.Holds);

        Assert.Collection(requests,
            request =>
            {
                var remnant = Assert.Single(request.ExpectedRemnants!);
                Assert.Equal((10m, 30m, ExpectedRemainderSource.OpenNest), (remnant.WidthIn, remnant.LengthIn, remnant.SourceType));
                Assert.Equal((nestId, "N-1001"), (request.OpenNestNestId!.Value, request.NestName));
            },
            request => Assert.Null(request.ExpectedRemnants));
    }

    [Fact]
    public void Label_names_substitutes_against_the_preferred_spec_and_leaves_equivalents_unlabeled()
    {
        MaterialSpec Spec(long id, string family, string? grade, string? finish) =>
            new() { MaterialSpecId = id, MaterialFamily = family, Grade = grade, Finish = finish, DisplayName = $"spec {id}", ThicknessIn = .25m };

        var labeled = NestHoldPlanner.Label(
        [
            (Spec(1, "Steel", "HR", null), 0),
            (Spec(2, "steel", "hr", ""), 1),
            (Spec(3, "Steel", "A1011", "P&O"), 2),
            (Spec(4, "Stainless", "304", "2B"), 3),
        ]);

        Assert.Equal([null, null, "A1011 P&O for HR", "Stainless 304 2B for Steel HR"], labeled.Select(spec => spec.SubstituteLabel));
    }

    private static NestSheetSlot[] Uncoded(decimal width, decimal length, int count) =>
        Enumerable.Repeat(new NestSheetSlot(width, length, null, null, null), count).ToArray();

    private static InventoryItemSummary Item(long id, string code, NestAcceptedSpec spec, decimal width, decimal length,
        string location = "S-1", decimal available = 1) => new()
    {
        InventoryItemId = id,
        PublicItemCode = code,
        MaterialSpecId = spec.MaterialSpecId,
        MaterialSpecDisplayName = spec.DisplayName,
        MaterialDescription = spec.DisplayName,
        ThicknessIn = .25m,
        ItemKind = InventoryItemKind.Drop,
        Status = InventoryItemStatus.Available,
        QuantityOnHand = available,
        AvailableQuantity = available,
        UsableWidthIn = width,
        UsableLengthIn = length,
        LocationCode = location,
        LastObservedAtUtc = DateTime.UtcNow,
        LastObservedByDisplayName = "T",
        IsStale = false,
    };
}
