using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using MaterialLedger.Data;
using MaterialLedger.Data.Closeout;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Pages.Closeout;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace MaterialLedger.Tests;

/// <summary>The page that records the cut result of every sheet of one nest in a single form.</summary>
public sealed class NestCloseoutPageTests
{
    private static readonly Guid Nest = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid OtherNest = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    // High ids: the hosted app seeds its own users, locations and material specs at startup.
    private const int OperatorId = 7001;
    private const long SpecId = 9001;
    private const long ShelfId = 9001;
    private const long DropSlotId = 9002;

    // ── Row logic: no database ──

    [Fact]
    public void Prefill_copies_every_expected_drop_in_sequence_without_preselecting_an_outcome()
    {
        var hold = Hold(41, expectedDrops: [(2, 8m, 16.25m), (1, 12.5m, 24m)]);

        var input = NestCutResultRows.Prefill(hold);

        // Unlike the single-sheet page: a pre-selected sheet would be submitted with every partial recording.
        Assert.Null(input.Outcome);
        Assert.False(NestCutResultRows.HasOutcome(input));
        Assert.Collection(input.Remnants,
            drop =>
            {
                Assert.Equal(12.5m, drop.MeasuredUsableWidthIn);
                Assert.Equal(24m, drop.MeasuredUsableLengthIn);
                Assert.Null(drop.DestinationLocationId);
            },
            drop =>
            {
                Assert.Equal(8m, drop.MeasuredUsableWidthIn);
                Assert.Equal(16.25m, drop.MeasuredUsableLengthIn);
                Assert.Null(drop.DestinationLocationId);
            });
    }

    [Fact]
    public void Prefill_falls_back_to_the_single_expected_remainder_of_older_holds()
    {
        var hold = Hold(41);
        hold.ExpectedRemainderWidthIn = 10m;
        hold.ExpectedRemainderLengthIn = 30m;

        var input = NestCutResultRows.Prefill(hold);

        Assert.Null(input.Outcome);
        var drop = Assert.Single(input.Remnants);
        Assert.Equal(10m, drop.MeasuredUsableWidthIn);
        Assert.Equal(30m, drop.MeasuredUsableLengthIn);
    }

    [Fact]
    public void Prefill_without_expected_drops_preselects_no_outcome_and_offers_one_blank_drop()
    {
        var input = NestCutResultRows.Prefill(Hold(41));

        Assert.Null(input.Outcome);
        Assert.False(NestCutResultRows.HasOutcome(input));
        var drop = Assert.Single(input.Remnants);
        Assert.Null(drop.MeasuredUsableWidthIn);
        Assert.Null(drop.MeasuredUsableLengthIn);
        Assert.Null(drop.DestinationLocationId);
    }

    [Fact]
    public void Prefill_gives_each_row_the_hold_id_its_own_correlation_id_and_the_row_version()
    {
        var first = NestCutResultRows.Prefill(Hold(41, rowVersion: [1, 2, 3, 4]));
        var second = NestCutResultRows.Prefill(Hold(42, rowVersion: [9, 9]));

        Assert.Equal(41, first.MaterialReservationId);
        Assert.Equal(42, second.MaterialReservationId);
        Assert.NotEqual(Guid.Empty, first.CorrelationId);
        Assert.NotEqual(first.CorrelationId, second.CorrelationId);
        Assert.Equal(Convert.ToBase64String([1, 2, 3, 4]), first.RowVersionBase64);
        Assert.Equal(Convert.ToBase64String([9, 9]), second.RowVersionBase64);
    }

    [Fact]
    public void Open_row_describes_the_sheet_from_the_hold()
    {
        var row = NestCutResultRows.Open(Hold(41, expectedDrops: [(1, 12.5m, 24m)]));

        Assert.False(row.IsRecorded);
        Assert.Null(row.Error);
        Assert.Equal("SHEET-41", row.ItemCode);
        Assert.Equal("A36 1/4in", row.Material);
        Assert.Equal("48 × 96 in", row.UsableSize);
        Assert.Equal("S-1", row.SourceLocation);
        Assert.Equal("12.5 × 24 in (OpenNest)", Assert.Single(row.ExpectedDrops));
        Assert.Equal("Ready for cutting", row.StatusLabel);
    }

    [Fact]
    public void Open_row_keeps_what_the_operator_entered_but_takes_identity_and_row_version_from_the_hold()
    {
        var hold = Hold(41, rowVersion: [5, 6, 7, 8], expectedDrops: [(1, 12.5m, 24m)]);
        var correlationId = Guid.NewGuid();
        var posted = new NestCutResultInput
        {
            MaterialReservationId = 41,
            CorrelationId = correlationId,
            RowVersionBase64 = Convert.ToBase64String([1, 1, 1, 1]),
            Outcome = ProductionConsumptionOutcome.NeedsReview,
            Notes = "edge burned",
            Remnants = [new CloseoutRemnantInput { MeasuredUsableWidthIn = 11m, MeasuredUsableLengthIn = 20m, DestinationLocationId = DropSlotId }]
        };

        var row = NestCutResultRows.Open(hold, posted, "try again");

        Assert.Equal("try again", row.Error);
        Assert.Equal(correlationId, row.Input.CorrelationId);
        Assert.Equal(ProductionConsumptionOutcome.NeedsReview, row.Input.Outcome);
        Assert.Equal("edge burned", row.Input.Notes);
        Assert.Equal(11m, Assert.Single(row.Input.Remnants).MeasuredUsableWidthIn);
        Assert.Equal(Convert.ToBase64String([5, 6, 7, 8]), row.Input.RowVersionBase64);
    }

    [Fact]
    public void Open_row_never_selects_an_outcome_the_operator_did_not_choose()
    {
        var hold = Hold(41, expectedDrops: [(1, 12.5m, 24m)]);
        var posted = new NestCutResultInput { MaterialReservationId = 41, CorrelationId = Guid.NewGuid(), Outcome = null };

        var fresh = NestCutResultRows.Open(hold);
        var reposted = NestCutResultRows.Open(hold, posted);

        Assert.Null(fresh.Input.Outcome);
        Assert.Equal(12.5m, Assert.Single(fresh.Input.Remnants).MeasuredUsableWidthIn);
        Assert.Null(reposted.Input.Outcome);
        Assert.Single(reposted.Input.Remnants);
    }

    [Fact]
    public void A_row_without_an_outcome_is_skipped_and_builds_no_request()
    {
        var input = NestCutResultRows.Prefill(Hold(41));

        Assert.False(NestCutResultRows.HasOutcome(input));
        Assert.False(NestCutResultRows.TryBuildRequest(input, out var request, out var error));
        Assert.Null(request);
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData(ProductionConsumptionOutcome.AllConsumed)]
    [InlineData(ProductionConsumptionOutcome.FullSheetReturned)]
    [InlineData(ProductionConsumptionOutcome.NeedsReview)]
    public void Request_for_an_outcome_without_drops_carries_hold_row_version_and_notes_only(ProductionConsumptionOutcome outcome)
    {
        var input = NestCutResultRows.Prefill(Hold(41, rowVersion: [1, 2, 3, 4], expectedDrops: [(1, 12.5m, 24m)]));
        input.Outcome = outcome;
        input.Notes = "  operator note  ";

        var request = BuildRequest(input);

        Assert.Equal(41, request.MaterialReservationId);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, request.ExpectedRowVersion);
        Assert.Equal(outcome, request.Outcome);
        Assert.Equal("operator note", request.Notes);
        Assert.Null(request.Remnants);
        Assert.Null(request.MeasuredUsableWidthIn);
        Assert.Null(request.MeasuredUsableLengthIn);
        Assert.Null(request.DestinationLocationId);
    }

    [Fact]
    public void Request_for_a_usable_drop_carries_every_measured_drop_and_ignores_blank_entries()
    {
        var input = NestCutResultRows.Prefill(Hold(41, expectedDrops: [(1, 12.5m, 24m), (2, 8m, 16m)]));
        input.Outcome = ProductionConsumptionOutcome.UsableDropCreated;
        input.Remnants[0].DestinationLocationId = DropSlotId;
        input.Remnants[1].MeasuredUsableLengthIn = 15.5m;
        input.Remnants[1].DestinationLocationId = ShelfId;
        input.Remnants.Add(new CloseoutRemnantInput());

        var request = BuildRequest(input);

        Assert.Equal(ProductionConsumptionOutcome.UsableDropCreated, request.Outcome);
        Assert.Equal(
            new[] { new UsableDropRequest(12.5m, 24m, DropSlotId), new UsableDropRequest(8m, 15.5m, ShelfId) },
            request.Remnants);
    }

    [Fact]
    public void Request_for_a_usable_drop_needs_a_complete_drop()
    {
        var prefilledWithoutDestination = NestCutResultRows.Prefill(Hold(41, expectedDrops: [(1, 12.5m, 24m)]));
        prefilledWithoutDestination.Outcome = ProductionConsumptionOutcome.UsableDropCreated;
        var noDrop = NestCutResultRows.Prefill(Hold(42));
        noDrop.Outcome = ProductionConsumptionOutcome.UsableDropCreated;
        var zeroWidth = NestCutResultRows.Prefill(Hold(43, expectedDrops: [(1, 12.5m, 24m)]));
        zeroWidth.Outcome = ProductionConsumptionOutcome.UsableDropCreated;
        zeroWidth.Remnants[0].MeasuredUsableWidthIn = 0m;
        zeroWidth.Remnants[0].DestinationLocationId = DropSlotId;

        Assert.False(NestCutResultRows.TryBuildRequest(prefilledWithoutDestination, out _, out var missingDestination));
        Assert.False(NestCutResultRows.TryBuildRequest(noDrop, out _, out var missingDrop));
        Assert.False(NestCutResultRows.TryBuildRequest(zeroWidth, out _, out var invalidSize));

        Assert.Contains("destination slot", missingDestination);
        Assert.Contains("at least one usable drop", missingDrop);
        Assert.Contains("greater than zero", invalidSize);
    }

    [Fact]
    public void Request_is_refused_for_a_malformed_row_version_or_overlong_notes()
    {
        var malformed = NestCutResultRows.Prefill(Hold(41));
        malformed.Outcome = ProductionConsumptionOutcome.AllConsumed;
        malformed.RowVersionBase64 = "not valid base64!";
        var overlong = NestCutResultRows.Prefill(Hold(42));
        overlong.Outcome = ProductionConsumptionOutcome.AllConsumed;
        overlong.Notes = new string('x', NestCutResultRows.NotesMaxLength + 1);

        Assert.False(NestCutResultRows.TryBuildRequest(malformed, out var malformedRequest, out var malformedError));
        Assert.False(NestCutResultRows.TryBuildRequest(overlong, out _, out var overlongError));

        Assert.Null(malformedRequest);
        Assert.NotNull(malformedError);
        Assert.Contains("1000", overlongError);
    }

    [Fact]
    public void Notes_are_measured_and_stored_with_the_line_breaks_the_textarea_counted()
    {
        // 500 lines of "x": 999 characters to the textarea's maxlength, 1498 as posted with CRLF.
        var multiLine = string.Join("\r\n", Enumerable.Repeat("x", 500));
        var fullLength = NestCutResultRows.Prefill(Hold(41));
        fullLength.Outcome = ProductionConsumptionOutcome.NeedsReview;
        fullLength.Notes = multiLine + "\r\n";
        var tooLong = NestCutResultRows.Prefill(Hold(42));
        tooLong.Outcome = ProductionConsumptionOutcome.NeedsReview;
        tooLong.Notes = multiLine + "\r\nxy";

        var request = BuildRequest(fullLength);

        Assert.Equal(string.Join("\n", Enumerable.Repeat("x", 500)), request.Notes);
        Assert.Equal(999, request.Notes!.Length);
        Assert.False(NestCutResultRows.TryBuildRequest(tooLong, out _, out var error));
        Assert.Contains("1000", error);
        Assert.Null(NestCutResultRows.NormalizeNotes(" \r\n "));
    }

    [Theory]
    [InlineData(0, 4, null)]
    [InlineData(0, 0, null)]
    [InlineData(3, 1, "Recorded 3 cut results. 1 sheet is still open.")]
    [InlineData(1, 2, "Recorded 1 cut result. 2 sheets are still open.")]
    [InlineData(4, 0, "Recorded 4 cut results. No sheet of this nest is still waiting for a cut result.")]
    [InlineData(1, 0, "Recorded 1 cut result. No sheet of this nest is still waiting for a cut result.")]
    public void Summary_describes_only_what_one_submission_recorded(int recordedNow, int stillOpen, string? expected)
    {
        Assert.Equal(expected, NestCutResultRows.Summary(recordedNow, stillOpen));
    }

    [Fact]
    public void Failures_are_described_in_material_hold_wording()
    {
        var messages = new[]
        {
            NestCutResultRows.DescribeFailure(new ReservationConcurrencyException("Reservation 41 was changed by someone else since it was loaded. Refresh and try again.")),
            NestCutResultRows.DescribeFailure(new DbUpdateException("save failed")),
            NestCutResultRows.DescribeFailure(new OperationConflictException(Guid.NewGuid())),
            NestCutResultRows.DescribeFailure(new InvalidOperationException("Reservation 41 is Released — only an Approved or AwaitingCloseout reservation can be closed out.")),
            NestCutResultRows.DescribeFailure(new ArgumentException("Record at least one usable drop.", "request"))
        };

        Assert.All(messages, message => Assert.DoesNotContain("reservation", message, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("material hold", messages[0]);
        Assert.Contains("material hold", messages[1]);
        Assert.StartsWith("Material hold 41 is Released", messages[3]);
        Assert.Equal("Record at least one usable drop.", messages[4]);
    }

    [Fact]
    public void Recorded_row_shows_the_ledgers_outcome_notes_and_new_drops()
    {
        var hold = Hold(41, status: ReservationStatus.ClosedConsumed);
        var consumption = new ProductionConsumption { MaterialReservationId = 41, Outcome = ProductionConsumptionOutcome.UsableDropCreated, Notes = "clean cut" };
        var dropItem = new InventoryItem
        {
            InventoryItemId = 900, PublicItemCode = "DROP-900",
            InventoryLocation = new InventoryLocation { InventoryLocationId = DropSlotId, LocationCode = "D-2", DisplayName = "Drop rack 2" }
        };
        var dropTransaction = new MaterialTransaction
        {
            InventoryItemId = 900, InventoryItem = dropItem, MaterialReservationId = 41,
            TransactionType = MaterialTransactionType.RemnantCreated, GeometryWidthInSnapshot = 12.5m, GeometryLengthInSnapshot = 24m
        };

        var row = NestCutResultRows.Recorded(hold, consumption, [dropTransaction], alreadyRecorded: false);

        Assert.True(row.IsRecorded);
        Assert.Equal(41, row.Input.MaterialReservationId);
        Assert.Null(row.Input.Outcome);
        Assert.Equal(ProductionConsumptionOutcome.UsableDropCreated, row.Recorded!.Outcome);
        Assert.Equal("clean cut", row.Recorded.Notes);
        Assert.False(row.Recorded.AlreadyRecorded);
        Assert.Equal(new NestCutRecordedDrop(900, "DROP-900", "12.5 × 24 in", "D-2"), Assert.Single(row.Recorded.Drops));
        Assert.Equal("Usable rectangular drop remains", NestCutResultRows.OutcomeLabel(row.Recorded.Outcome));
    }

    // ── Page model: in-memory database, recording cut-result service ──

    [Fact]
    public async Task Get_lists_only_this_nests_holds_that_can_have_a_cut_result_recorded()
    {
        await using var db = await SeedAsync(
            new HoldSeed(41, Nest, ReservationStatus.Approved, ExpectedDrops: [(12.5m, 24m)]),
            new HoldSeed(42, Nest, ReservationStatus.AwaitingCloseout),
            new HoldSeed(43, Nest, ReservationStatus.Proposed),
            new HoldSeed(44, Nest, ReservationStatus.ClosedConsumed),
            new HoldSeed(45, Nest, ReservationStatus.Released),
            new HoldSeed(46, OtherNest, ReservationStatus.Approved));
        var model = NewModel(db, new LedgerWritingCloseoutService(db));

        var action = await model.OnGetAsync(Nest);

        Assert.IsType<PageResult>(action);
        Assert.Equal(Nest, model.NestId);
        Assert.Equal("N-100", model.NestName);
        Assert.Equal(new long[] { 41, 42 }, model.Sheets.Select(x => x.Input.MaterialReservationId));
        Assert.All(model.Sheets, sheet => Assert.False(sheet.IsRecorded));
        Assert.All(model.Sheets, sheet => Assert.Null(sheet.Input.Outcome));
        Assert.Equal(12.5m, Assert.Single(model.Sheets[0].Input.Remnants).MeasuredUsableWidthIn);
        Assert.Null(Assert.Single(model.Sheets[1].Input.Remnants).MeasuredUsableWidthIn);
        Assert.Equal(1, model.AwaitingApprovalCount);
        Assert.Equal(new[] { "D-2", "S-1" }, model.DestinationChoices.Select(x => x.LocationCode));
        Assert.Null(model.Confirmation);
        Assert.Null(model.Error);
    }

    [Fact]
    public async Task Get_for_a_nest_with_nothing_to_record_reports_holds_still_waiting_for_approval()
    {
        await using var db = await SeedAsync(
            new HoldSeed(43, Nest, ReservationStatus.Proposed),
            new HoldSeed(44, Nest, ReservationStatus.ClosedConsumed));
        var model = NewModel(db, new LedgerWritingCloseoutService(db));

        await model.OnGetAsync(Nest);

        Assert.Empty(model.Sheets);
        Assert.False(model.AllRecorded);
        Assert.Equal(1, model.AwaitingApprovalCount);
        Assert.Equal("N-100", model.NestName);
    }

    [Fact]
    public async Task Post_records_each_sheet_with_an_outcome_once_and_leaves_the_others_open()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest), new HoldSeed(42, Nest), new HoldSeed(43, Nest));
        var closeout = new LedgerWritingCloseoutService(db);
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.AllConsumed;
        rows[0].Notes = "scrap skeleton";
        rows[2].Outcome = ProductionConsumptionOutcome.FullSheetReturned;
        var model = NewModel(db, closeout);
        model.Rows = rows;

        var action = await model.OnPostAsync(Nest);

        Assert.IsType<PageResult>(action);
        Assert.Collection(closeout.Calls,
            call =>
            {
                Assert.Equal(rows[0].CorrelationId, call.CorrelationId);
                Assert.Equal(41, call.Request.MaterialReservationId);
                Assert.Equal(ProductionConsumptionOutcome.AllConsumed, call.Request.Outcome);
                Assert.Equal(new byte[] { 1, 2, 3, 41 }, call.Request.ExpectedRowVersion);
                Assert.Equal("scrap skeleton", call.Request.Notes);
                Assert.Equal(OperatorId, call.ConfirmedBy);
            },
            call =>
            {
                Assert.Equal(rows[2].CorrelationId, call.CorrelationId);
                Assert.Equal(43, call.Request.MaterialReservationId);
                Assert.Equal(ProductionConsumptionOutcome.FullSheetReturned, call.Request.Outcome);
            });
        Assert.Equal(new long[] { 41, 42, 43 }, model.Sheets.Select(x => x.Input.MaterialReservationId));
        Assert.Equal(new[] { true, false, true }, model.Sheets.Select(x => x.IsRecorded));
        Assert.Equal(ProductionConsumptionOutcome.AllConsumed, model.Sheets[0].Recorded!.Outcome);
        Assert.Equal("scrap skeleton", model.Sheets[0].Recorded!.Notes);
        Assert.False(model.Sheets[0].Recorded!.AlreadyRecorded);
        Assert.Null(model.Sheets[1].Error);
        Assert.Equal(rows[1].CorrelationId, model.Sheets[1].Input.CorrelationId);
        Assert.Equal("Recorded 2 cut results. 1 sheet is still open.", model.Confirmation);
        Assert.Null(model.Error);
        Assert.False(model.AllRecorded);
        Assert.Equal(1, model.OpenCount);
    }

    [Fact]
    public async Task Post_recording_one_sheet_leaves_untouched_sheets_with_expected_drops_open_and_error_free()
    {
        await using var db = await SeedAsync(
            new HoldSeed(41, Nest, ExpectedDrops: [(12.5m, 24m)]),
            new HoldSeed(42, Nest, ExpectedDrops: [(8m, 16m)]),
            new HoldSeed(43, Nest, ExpectedDrops: [(10m, 30m)]));
        var closeout = new LedgerWritingCloseoutService(db);
        var rows = await RoundTripAsync(db, closeout);
        rows[1].Outcome = ProductionConsumptionOutcome.AllConsumed;
        var model = NewModel(db, closeout);
        model.Rows = rows;

        await model.OnPostAsync(Nest);

        Assert.Equal(42, Assert.Single(closeout.Calls).Request.MaterialReservationId);
        Assert.Equal(new[] { false, true, false }, model.Sheets.Select(x => x.IsRecorded));
        Assert.All(model.Sheets, sheet => Assert.Null(sheet.Error));
        Assert.Null(model.Sheets[0].Input.Outcome);
        Assert.Equal(12.5m, Assert.Single(model.Sheets[0].Input.Remnants).MeasuredUsableWidthIn);
        Assert.Null(model.Sheets[2].Input.Outcome);
        Assert.Equal("Recorded 1 cut result. 2 sheets are still open.", model.Confirmation);
        Assert.Null(model.Error);
    }

    [Fact]
    public async Task Post_without_any_outcome_records_nothing_and_shows_a_page_level_error()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest), new HoldSeed(42, Nest));
        var closeout = new LedgerWritingCloseoutService(db);
        var model = NewModel(db, closeout);
        model.Rows = await RoundTripAsync(db, closeout);

        await model.OnPostAsync(Nest);

        Assert.Empty(closeout.Calls);
        Assert.Equal("Choose a cut result for at least one sheet, then record the cut results.", model.Error);
        Assert.Null(model.Confirmation);
        Assert.All(model.Sheets, sheet => Assert.False(sheet.IsRecorded));
        Assert.Equal(2, model.Sheets.Count);
    }

    [Fact]
    public async Task Post_keeps_a_failed_sheet_editable_with_its_own_error_while_the_others_are_recorded()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest), new HoldSeed(42, Nest));
        var closeout = new LedgerWritingCloseoutService(db);
        closeout.Failures[42] = new ReservationConcurrencyException("Reservation 42 was changed by someone else since it was loaded. Refresh and try again.");
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.AllConsumed;
        rows[1].Outcome = ProductionConsumptionOutcome.NeedsReview;
        rows[1].Notes = "sheet missing";
        var model = NewModel(db, closeout);
        model.Rows = rows;

        await model.OnPostAsync(Nest);

        Assert.Equal(2, closeout.Calls.Count);
        Assert.True(model.Sheets[0].IsRecorded);
        var failed = model.Sheets[1];
        Assert.False(failed.IsRecorded);
        Assert.Contains("material hold was changed by someone else", failed.Error);
        Assert.Equal(ProductionConsumptionOutcome.NeedsReview, failed.Input.Outcome);
        Assert.Equal("sheet missing", failed.Input.Notes);
        Assert.Equal(rows[1].CorrelationId, failed.Input.CorrelationId);
        Assert.Equal("Recorded 1 cut result. 1 sheet is still open.", model.Confirmation);
        Assert.Equal("1 cut result could not be recorded. See the sheet marked below.", model.Error);
    }

    [Theory]
    [MemberData(nameof(HandledFailures))]
    public async Task Post_reports_every_failure_the_single_sheet_page_handles_on_its_own_row(Exception failure)
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest), new HoldSeed(42, Nest));
        var closeout = new LedgerWritingCloseoutService(db);
        closeout.Failures[41] = failure;
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.AllConsumed;
        rows[1].Outcome = ProductionConsumptionOutcome.AllConsumed;
        var model = NewModel(db, closeout);
        model.Rows = rows;

        await model.OnPostAsync(Nest);

        Assert.NotNull(model.Sheets[0].Error);
        Assert.False(model.Sheets[0].IsRecorded);
        Assert.True(model.Sheets[1].IsRecorded);
    }

    public static TheoryData<Exception> HandledFailures() => new()
    {
        new ArgumentException("Record at least one usable drop.", "request"),
        new FormatException("bad format"),
        new InvalidOperationException("Destination location 99 does not exist."),
        new ReservationConcurrencyException("stale row version"),
        new OperationConflictException(Guid.NewGuid()),
        new DbUpdateException("save failed")
    };

    [Fact]
    public async Task Post_gives_a_conflicting_row_a_new_correlation_id_for_its_retry()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest));
        var closeout = new LedgerWritingCloseoutService(db);
        closeout.Failures[41] = new OperationConflictException(Guid.NewGuid());
        var rows = await RoundTripAsync(db, closeout);
        var submittedCorrelationId = rows[0].CorrelationId;
        rows[0].Outcome = ProductionConsumptionOutcome.AllConsumed;
        var model = NewModel(db, closeout);
        model.Rows = rows;

        await model.OnPostAsync(Nest);

        Assert.Equal(submittedCorrelationId, Assert.Single(closeout.Calls).CorrelationId);
        Assert.NotEqual(submittedCorrelationId, model.Sheets[0].Input.CorrelationId);
        Assert.NotEqual(Guid.Empty, model.Sheets[0].Input.CorrelationId);
    }

    [Fact]
    public async Task Post_does_not_call_the_service_for_an_incomplete_drop_and_keeps_what_was_entered()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest, ExpectedDrops: [(12.5m, 24m)]));
        var closeout = new LedgerWritingCloseoutService(db);
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.UsableDropCreated;
        var model = NewModel(db, closeout);
        model.Rows = rows;

        await model.OnPostAsync(Nest);

        Assert.Empty(closeout.Calls);
        var sheet = Assert.Single(model.Sheets);
        Assert.False(sheet.IsRecorded);
        Assert.Contains("destination slot", sheet.Error);
        Assert.Equal(ProductionConsumptionOutcome.UsableDropCreated, sheet.Input.Outcome);
        Assert.Equal(12.5m, Assert.Single(sheet.Input.Remnants).MeasuredUsableWidthIn);
        Assert.Null(model.Confirmation);
    }

    [Fact]
    public async Task Post_shows_the_new_drop_item_codes_of_a_recorded_usable_drop()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest, ExpectedDrops: [(12.5m, 24m), (8m, 16m)]));
        var closeout = new LedgerWritingCloseoutService(db);
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.UsableDropCreated;
        rows[0].Remnants[0].DestinationLocationId = DropSlotId;
        rows[0].Remnants[1].DestinationLocationId = ShelfId;
        var model = NewModel(db, closeout);
        model.Rows = rows;

        await model.OnPostAsync(Nest);

        var request = Assert.Single(closeout.Calls).Request;
        Assert.Equal(new[] { new UsableDropRequest(12.5m, 24m, DropSlotId), new UsableDropRequest(8m, 16m, ShelfId) }, request.Remnants);
        var sheet = Assert.Single(model.Sheets);
        Assert.Equal(
            new[] { new NestCutRecordedDrop(1000, "DROP-1000", "12.5 × 24 in", "D-2"), new NestCutRecordedDrop(1002, "DROP-1002", "8 × 16 in", "S-1") },
            sheet.Recorded!.Drops);
        Assert.True(model.AllRecorded);
        Assert.Equal("Recorded 1 cut result. No sheet of this nest is still waiting for a cut result.", model.Confirmation);
    }

    [Fact]
    public async Task Post_ignores_rows_that_are_not_open_holds_of_this_nest()
    {
        await using var db = await SeedAsync(
            new HoldSeed(41, Nest),
            new HoldSeed(43, Nest, ReservationStatus.Proposed),
            new HoldSeed(45, Nest, ReservationStatus.Released),
            new HoldSeed(46, OtherNest));
        var closeout = new LedgerWritingCloseoutService(db);
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.AllConsumed;
        foreach (var foreignId in new long[] { 43, 45, 46, 999 })
        {
            rows.Add(new NestCutResultInput
            {
                MaterialReservationId = foreignId, CorrelationId = Guid.NewGuid(),
                RowVersionBase64 = Convert.ToBase64String([1, 2, 3, (byte)foreignId]),
                Outcome = ProductionConsumptionOutcome.AllConsumed
            });
        }
        var model = NewModel(db, closeout);
        model.Rows = rows;

        await model.OnPostAsync(Nest);

        Assert.Equal(41, Assert.Single(closeout.Calls).Request.MaterialReservationId);
        Assert.Equal(41, Assert.Single(model.Sheets).Input.MaterialReservationId);
        Assert.Equal(4, model.NoLongerOpenCount);
        Assert.Equal(ReservationStatus.Approved, (await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == 46)).Status);
    }

    [Fact]
    public async Task Post_sends_a_hold_posted_twice_to_the_service_only_once()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest));
        var closeout = new LedgerWritingCloseoutService(db);
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.AllConsumed;
        rows.Add(new NestCutResultInput { MaterialReservationId = 41, CorrelationId = Guid.NewGuid(), Outcome = ProductionConsumptionOutcome.FullSheetReturned });
        var model = NewModel(db, closeout);
        model.Rows = rows;

        await model.OnPostAsync(Nest);

        Assert.Equal(ProductionConsumptionOutcome.AllConsumed, Assert.Single(closeout.Calls).Request.Outcome);
        Assert.Single(model.Sheets);
    }

    [Fact]
    public async Task Second_post_keeps_recorded_sheets_done_without_resubmitting_them()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest), new HoldSeed(42, Nest));
        var closeout = new LedgerWritingCloseoutService(db);
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.AllConsumed;
        var first = NewModel(db, closeout);
        first.Rows = rows;
        await first.OnPostAsync(Nest);

        // The re-rendered form: the recorded sheet posts only its hold id, the open one its inputs.
        var secondRows = first.Sheets.Select(x => x.Input).ToList();
        Assert.Null(secondRows[0].Outcome);
        secondRows[1].Outcome = ProductionConsumptionOutcome.NeedsReview;
        var second = NewModel(db, closeout);
        second.Rows = secondRows;
        await second.OnPostAsync(Nest);

        Assert.Equal(new long[] { 41, 42 }, closeout.Calls.Select(x => x.Request.MaterialReservationId));
        Assert.All(second.Sheets, sheet => Assert.True(sheet.IsRecorded));
        Assert.All(second.Sheets, sheet => Assert.False(sheet.Recorded!.AlreadyRecorded));
        Assert.Equal(ProductionConsumptionOutcome.AllConsumed, second.Sheets[0].Recorded!.Outcome);
        Assert.Equal(ProductionConsumptionOutcome.NeedsReview, second.Sheets[1].Recorded!.Outcome);
        Assert.True(second.AllRecorded);
        Assert.Equal("Recorded 1 cut result. No sheet of this nest is still waiting for a cut result.", second.Confirmation);
        Assert.Null(second.Error);
    }

    [Fact]
    public async Task Second_post_with_nothing_chosen_does_not_confirm_what_an_earlier_post_recorded()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest), new HoldSeed(42, Nest), new HoldSeed(43, Nest));
        var closeout = new LedgerWritingCloseoutService(db);
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.AllConsumed;
        var first = NewModel(db, closeout);
        first.Rows = rows;
        await first.OnPostAsync(Nest);
        Assert.Equal("Recorded 1 cut result. 2 sheets are still open.", first.Confirmation);

        var second = NewModel(db, closeout);
        second.Rows = first.Sheets.Select(x => x.Input).ToList();
        await second.OnPostAsync(Nest);

        Assert.Single(closeout.Calls);
        Assert.Null(second.Confirmation);
        Assert.Equal("Choose a cut result for at least one sheet, then record the cut results.", second.Error);
        Assert.Equal(new[] { true, false, false }, second.Sheets.Select(x => x.IsRecorded));
    }

    [Fact]
    public async Task Second_post_that_only_fails_does_not_confirm_what_an_earlier_post_recorded()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest), new HoldSeed(42, Nest));
        var closeout = new LedgerWritingCloseoutService(db);
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.AllConsumed;
        var first = NewModel(db, closeout);
        first.Rows = rows;
        await first.OnPostAsync(Nest);

        closeout.Failures[42] = new ReservationConcurrencyException("stale row version");
        var secondRows = first.Sheets.Select(x => x.Input).ToList();
        secondRows[1].Outcome = ProductionConsumptionOutcome.AllConsumed;
        var second = NewModel(db, closeout);
        second.Rows = secondRows;
        await second.OnPostAsync(Nest);

        Assert.Null(second.Confirmation);
        Assert.Equal("1 cut result could not be recorded. See the sheet marked below.", second.Error);
        Assert.True(second.Sheets[0].IsRecorded);
        Assert.NotNull(second.Sheets[1].Error);
    }

    [Fact]
    public async Task Submitting_the_same_form_twice_shows_the_recorded_result_instead_of_recording_again()
    {
        await using var db = await SeedAsync(new HoldSeed(41, Nest));
        var closeout = new LedgerWritingCloseoutService(db);
        var rows = await RoundTripAsync(db, closeout);
        rows[0].Outcome = ProductionConsumptionOutcome.AllConsumed;
        var first = NewModel(db, closeout);
        first.Rows = rows;
        await first.OnPostAsync(Nest);

        var again = NewModel(db, closeout);
        again.Rows = rows;
        await again.OnPostAsync(Nest);

        Assert.Single(closeout.Calls);
        var sheet = Assert.Single(again.Sheets);
        Assert.Equal(ProductionConsumptionOutcome.AllConsumed, sheet.Recorded!.Outcome);
        Assert.True(sheet.Recorded.AlreadyRecorded);
        Assert.Equal(0, again.NoLongerOpenCount);
        Assert.Null(again.Confirmation);
        Assert.Null(again.Error);
    }

    // ── Rendered page: the real app in-process, in-memory database, test sign-in, stand-in cut-result service ──

    [Fact]
    public async Task Rendered_form_has_one_set_of_inputs_per_sheet_with_the_expected_drop_prefilled()
    {
        await using var factory = new NestPageFactory();
        await factory.SeedAsync(new HoldSeed(41, Nest, ExpectedDrops: [(12.5m, 24m)]), new HoldSeed(42, Nest));
        using var client = factory.CreateOperatorClient();

        var document = await client.GetStringAsync($"/Closeout/Nest/{Nest}");
        var html = PageSection(document);

        Assert.Contains("<title>Record nest cut results - Material Ledger</title>", document);
        Assert.Contains("<h1>Record cut results — N-100</h1>", html);
        Assert.Equal(1, CountOccurrences(html, "name=\"__RequestVerificationToken\""));
        Assert.Equal(1, CountOccurrences(html, "name=\"Rows[0].MaterialReservationId\" value=\"41\""));
        Assert.Equal(1, CountOccurrences(html, "name=\"Rows[1].MaterialReservationId\" value=\"42\""));
        foreach (var field in new[] { "MaterialReservationId", "CorrelationId", "RowVersionBase64", "Notes", "Remnants[0].MeasuredUsableWidthIn", "Remnants[0].DestinationLocationId" })
        {
            Assert.Equal(1, CountOccurrences(html, $"name=\"Rows[0].{field}\""));
            Assert.Equal(1, CountOccurrences(html, $"name=\"Rows[1].{field}\""));
        }
        Assert.Equal(5, CountOccurrences(html, "name=\"Rows[0].Outcome\""));
        // Every sheet starts on "Not recorded yet", also the one with an expected drop.
        Assert.Contains("id=\"outcome-none-0\" type=\"radio\" name=\"Rows[0].Outcome\" value=\"\" checked=\"checked\"", html);
        Assert.Contains("id=\"outcome-none-1\" type=\"radio\" name=\"Rows[1].Outcome\" value=\"\" checked=\"checked\"", html);
        Assert.Equal(2, CountOccurrences(html, "checked=\"checked\""));
        Assert.Contains("id=\"outcome-drop-0\" type=\"radio\" name=\"Rows[0].Outcome\" value=\"UsableDropCreated\" />", html);
        Assert.Contains("name=\"Rows[0].Remnants[0].MeasuredUsableWidthIn\" value=\"12.5\"", html);
        Assert.Contains("name=\"Rows[0].Remnants[0].MeasuredUsableLengthIn\" value=\"24\"", html);
        Assert.Contains("name=\"Rows[1].Remnants[0].MeasuredUsableWidthIn\" type=\"number\"", html);
        Assert.Contains($"<option value=\"{DropSlotId}\">D-2 — Drop rack 2</option>", html);
        Assert.Contains("name=\"Rows[__row__].Remnants[__index__].DestinationLocationId\"", html);
        Assert.Contains(">Record cut results</button>", html);
        Assert.Matches($"href=\"/Nests/Details/{Nest}\">Back to nest</a>", html);
        Assert.Contains("href=\"/Closeout\">Back to cut-result queue</a>", html);
    }

    [Fact]
    public async Task Rendered_form_posts_back_records_the_chosen_sheet_and_leaves_the_other_open()
    {
        await using var factory = new NestPageFactory();
        await factory.SeedAsync(new HoldSeed(41, Nest, ExpectedDrops: [(12.5m, 24m)]), new HoldSeed(42, Nest));
        using var client = factory.CreateOperatorClient();
        var form = PageSection(await client.GetStringAsync($"/Closeout/Nest/{Nest}"));

        var response = await client.PostAsync($"/Closeout/Nest/{Nest}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = FieldValue(form, "__RequestVerificationToken"),
            ["Rows[0].MaterialReservationId"] = "41",
            ["Rows[0].CorrelationId"] = FieldValue(form, "Rows[0].CorrelationId"),
            ["Rows[0].RowVersionBase64"] = FieldValue(form, "Rows[0].RowVersionBase64"),
            ["Rows[0].Outcome"] = "UsableDropCreated",
            ["Rows[0].Remnants[0].MeasuredUsableWidthIn"] = "12.25",
            ["Rows[0].Remnants[0].MeasuredUsableLengthIn"] = "24",
            ["Rows[0].Remnants[0].DestinationLocationId"] = DropSlotId.ToString(),
            ["Rows[0].Notes"] = "trimmed one edge\r\nsecond line",
            ["Rows[1].MaterialReservationId"] = "42",
            ["Rows[1].CorrelationId"] = FieldValue(form, "Rows[1].CorrelationId"),
            ["Rows[1].RowVersionBase64"] = FieldValue(form, "Rows[1].RowVersionBase64"),
            ["Rows[1].Outcome"] = "",
            ["Rows[1].Remnants[0].MeasuredUsableWidthIn"] = "",
            ["Rows[1].Remnants[0].MeasuredUsableLengthIn"] = "",
            ["Rows[1].Remnants[0].DestinationLocationId"] = "",
            ["Rows[1].Notes"] = ""
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = PageSection(await response.Content.ReadAsStringAsync());
        Assert.Contains("<p class=\"alert-success\" role=\"status\">Recorded 1 cut result. 1 sheet is still open.</p>", html);
        Assert.DoesNotContain("role=\"alert\"", html);
        Assert.Contains("<strong>Cut result recorded:</strong> Usable rectangular drop remains", html);
        Assert.Contains("<a href=\"/Inventory/Details/1000\"><strong>DROP-1000</strong></a> — 12.25 × 24 in, placed in D-2", html);
        Assert.Contains("Notes: trimmed one edge\nsecond line", html);
        Assert.Contains("name=\"Rows[0].MaterialReservationId\" value=\"41\"", html);
        Assert.DoesNotContain("name=\"Rows[0].Outcome\"", html);
        Assert.DoesNotContain("name=\"Rows[0].CorrelationId\"", html);
        Assert.Contains("id=\"outcome-none-1\" type=\"radio\" name=\"Rows[1].Outcome\" value=\"\" checked=\"checked\"", html);
        Assert.Equal(FieldValue(form, "Rows[1].CorrelationId"), FieldValue(html, "Rows[1].CorrelationId"));
        Assert.Contains(">Record cut results</button>", html);
        Assert.Equal(ReservationStatus.ClosedConsumed, await factory.HoldStatusAsync(41));
        Assert.Equal(ReservationStatus.Approved, await factory.HoldStatusAsync(42));
    }

    [Fact]
    public async Task Rendered_page_offers_the_way_back_once_every_sheet_is_recorded_and_an_empty_state_afterwards()
    {
        await using var factory = new NestPageFactory();
        await factory.SeedAsync(new HoldSeed(41, Nest), new HoldSeed(43, Nest, ReservationStatus.Proposed));
        using var client = factory.CreateOperatorClient();
        var form = PageSection(await client.GetStringAsync($"/Closeout/Nest/{Nest}"));

        var response = await client.PostAsync($"/Closeout/Nest/{Nest}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = FieldValue(form, "__RequestVerificationToken"),
            ["Rows[0].MaterialReservationId"] = "41",
            ["Rows[0].CorrelationId"] = FieldValue(form, "Rows[0].CorrelationId"),
            ["Rows[0].RowVersionBase64"] = FieldValue(form, "Rows[0].RowVersionBase64"),
            ["Rows[0].Outcome"] = "AllConsumed"
        }));
        var recorded = PageSection(await response.Content.ReadAsStringAsync());
        var afterwards = PageSection(await client.GetStringAsync($"/Closeout/Nest/{Nest}"));

        Assert.Contains("<p class=\"alert-success\" role=\"status\">Recorded 1 cut result. No sheet of this nest is still waiting for a cut result.</p>", recorded);
        Assert.Contains("<strong>Cut result recorded:</strong> Nothing usable remains", recorded);
        Assert.DoesNotContain("type=\"submit\"", recorded);
        Assert.Matches($"<a class=\"button button-primary\" href=\"/Nests/Details/{Nest}\">Back to nest</a>", recorded);
        Assert.Contains("<a class=\"button button-secondary\" href=\"/Closeout\">Back to cut-result queue</a>", recorded);
        Assert.Contains("<p class=\"empty-state\">No material holds for this nest are waiting for a cut result.</p>", afterwards);
        Assert.Contains("1 material hold for this nest is still waiting for approval.", afterwards);
        Assert.DoesNotContain("<form", afterwards);
        Assert.Matches($"href=\"/Nests/Details/{Nest}\">Back to nest</a>", afterwards);
    }

    [Theory]
    [InlineData("Operator", HttpStatusCode.OK)]
    [InlineData("Manager", HttpStatusCode.OK)]
    [InlineData("Programmer", HttpStatusCode.Forbidden)]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    public async Task Rendered_page_is_for_operators_and_managers(string? role, HttpStatusCode expected)
    {
        await using var factory = new NestPageFactory();
        await factory.SeedAsync(new HoldSeed(41, Nest));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (role is not null)
            client.DefaultRequestHeaders.Add(TestAuthenticationHandler.RoleHeader, role);

        var response = await client.GetAsync($"/Closeout/Nest/{Nest}");

        Assert.Equal(expected, response.StatusCode);
    }

    // ── Page source ──

    [Fact]
    public void Page_keeps_the_route_other_pages_link_to_and_the_cut_result_policy()
    {
        var page = ReadCloseoutPage("Nest.cshtml");
        var model = ReadCloseoutPage("Nest.cshtml.cs");

        Assert.Contains("@page \"{nestId:guid}\"", page);
        Assert.Contains("Layout = \"Shared/_Layout\"", page);
        Assert.Contains("ViewData[\"Title\"]", page);
        Assert.Contains("[Authorize(Policy = MaterialLedgerPolicies.RequireOperatorOrManager)]\r\npublic class NestModel", model.ReplaceLineEndings("\r\n"));
        Assert.Contains("OnGetAsync([FromRoute] Guid nestId)", model);
        Assert.Contains("OnPostAsync([FromRoute] Guid nestId)", model);
    }

    [Fact]
    public void Page_model_reads_holds_from_the_ledger_and_never_asks_OpenNest()
    {
        var model = ReadCloseoutPage("Nest.cshtml.cs");

        Assert.Contains("x.OpenNestNestId == NestId", model);
        Assert.Contains("This deliberately differs from the single-sheet page", model);
        Assert.Contains("x.Status == ReservationStatus.Approved || x.Status == ReservationStatus.AwaitingCloseout", model);
        Assert.Contains("Select(x => x.NestName)", model);
        Assert.DoesNotContain("OpenNestCutNestService", model);
        Assert.DoesNotContain("HttpClient", model);
        Assert.DoesNotContain("MaterialLedger.Web.Services", model);
    }

    [Fact]
    public void Page_model_calls_the_cut_result_service_per_row_and_catches_what_the_single_sheet_page_catches()
    {
        var model = ReadCloseoutPage("Nest.cshtml.cs").ReplaceLineEndings("\n");
        var details = ReadCloseoutPage("Details.cshtml.cs").ReplaceLineEndings("\n");
        const string caught = "catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException\n";
        const string caughtRest = "or ReservationConcurrencyException or OperationConflictException or DbUpdateException)";

        Assert.Contains(caught, details);
        Assert.Contains(caughtRest, details);
        Assert.Contains(caught, model);
        Assert.Contains(caughtRest, model);
        Assert.Equal(1, CountOccurrences(model, "closeout.CloseoutConsumptionAsync(input.CorrelationId, request, userId)"));
        Assert.Contains("db.ChangeTracker.Clear();", model);
    }

    [Fact]
    public void Page_has_one_form_with_a_single_responsive_set_of_inputs()
    {
        var page = ReadCloseoutPage("Nest.cshtml");

        Assert.Equal(1, CountOccurrences(page, "<form"));
        Assert.Contains("<form method=\"post\"", page);
        Assert.Equal(1, CountOccurrences(page, "@Html.AntiForgeryToken()"));
        Assert.Equal(1, CountOccurrences(page, "type=\"submit\""));
        Assert.Contains(">Record cut results</button>", page);
        Assert.DoesNotContain("<table", page);
        Assert.DoesNotContain("desktop-table", page);
        Assert.DoesNotContain("mobile-card", page);
        Assert.DoesNotContain("asp-for", page);
        Assert.Equal(1, CountOccurrences(page, "@for (var i = 0; i < Model.Sheets.Count; i++)"));
        foreach (var field in new[] { "MaterialReservationId", "CorrelationId", "RowVersionBase64", "Notes" })
            Assert.Equal(1, CountOccurrences(page, $"name=\"Rows[@i].{field}\""));
        foreach (var field in new[] { "MeasuredUsableWidthIn", "MeasuredUsableLengthIn", "DestinationLocationId" })
        {
            Assert.Equal(1, CountOccurrences(page, $"name=\"Rows[@i].Remnants[@index].{field}\""));
            Assert.Equal(1, CountOccurrences(page, $"name=\"Rows[__row__].Remnants[__index__].{field}\""));
        }
    }

    [Fact]
    public void Each_sheet_offers_the_four_outcomes_of_the_single_sheet_page_and_a_way_to_leave_it_open()
    {
        var page = ReadCloseoutPage("Nest.cshtml");
        var details = ReadCloseoutPage("Details.cshtml");

        foreach (var outcome in Enum.GetNames<ProductionConsumptionOutcome>())
            Assert.Equal(1, CountOccurrences(page, $"type=\"radio\" name=\"Rows[@i].Outcome\" value=\"{outcome}\""));
        Assert.Equal(1, CountOccurrences(page, "type=\"radio\" name=\"Rows[@i].Outcome\" value=\"\" checked=\"@(input.Outcome is null)\""));
        Assert.Equal(5, CountOccurrences(page, "name=\"Rows[@i].Outcome\""));
        foreach (var text in new[]
        {
            "After the cut, what remains?",
            "Select the one physical outcome that was observed.",
            "<strong>Nothing usable remains</strong><small>Material was consumed or remaining pieces are scrap.</small>",
            "<strong>Full sheet returned</strong><small>The original sheet is back in its source location.</small>",
            "<strong>Usable rectangular drop remains</strong><small>Measure it and record where it was placed.</small>",
            "<strong>Material needs review</strong><small>Use when the physical outcome is unknown or needs follow-up.</small>",
            "Record every usable rectangular drop. Estimated sizes are prefilled from the job;",
            "Measured usable width (in)",
            "Measured usable length (in)",
            "Destination slot",
            "Add another drop",
            "Notes (optional; explain review-needed outcomes)"
        })
        {
            Assert.Contains(text, details);
            Assert.Contains(text, page);
        }
    }

    [Fact]
    public void Drop_fields_are_hidden_per_sheet_by_a_script_and_stay_usable_without_it()
    {
        var page = ReadCloseoutPage("Nest.cshtml");
        var css = CssTestHelper.ReadEffectiveAppCss();

        Assert.Contains("<fieldset class=\"nest-cut-drop-fields\" data-outcome=\"UsableDropCreated\">", page);
        Assert.Contains("data-cut-row=\"@i\"", page);
        Assert.Contains("fields.hidden = !chosen || chosen.value !== fields.dataset.outcome", page);
        Assert.Contains(".nest-cut-drop-fields[hidden]", css);
        // One submit per click; the button is only ever disabled by the script, so the form works without it.
        Assert.Contains("form.addEventListener(\"submit\", () => { submitButton.disabled = true; });", page);
        Assert.Contains("window.addEventListener(\"pageshow\", () => { submitButton.disabled = false; });", page);
        Assert.Contains("<button type=\"submit\" class=\"button button-primary\" data-cut-submit>Record cut results</button>", page);
        Assert.Contains("form?.querySelector(\"[data-cut-submit]\")", page);
        Assert.DoesNotContain(" disabled", page.Replace("submitButton.disabled", ""));
        // The single-sheet rule hides .closeout-drop-fields inside .closeout-decision unless #outcome-drop is checked;
        // reusing either class here would hide every sheet's drop fields, script or no script.
        Assert.DoesNotContain("closeout-decision", page);
        Assert.DoesNotContain("closeout-drop-fields", page);
        Assert.DoesNotContain(" hidden>", page);
        Assert.DoesNotContain(" required", page);
    }

    [Fact]
    public void Page_confirms_what_was_recorded_and_links_back_to_the_nest_and_the_queue()
    {
        var page = ReadCloseoutPage("Nest.cshtml");

        Assert.Contains("<p class=\"alert-success\" role=\"status\">@Model.Confirmation</p>", page);
        Assert.Contains("<p class=\"form-error\" role=\"alert\">@Model.Error</p>", page);
        Assert.Contains("<p class=\"form-error\" role=\"alert\">@row.Error</p>", page);
        Assert.Contains("No material holds for this nest are waiting for a cut result.", page);
        Assert.Contains("Every sheet starts as “Not recorded yet”; a sheet left that way stays open", page);
        Assert.Contains("still waiting for approval", page);
        Assert.Contains("asp-page=\"/Nests/Details\" asp-route-id=\"@Model.NestId\">Back to nest</a>", page);
        Assert.Contains("asp-page=\"Index\">Back to cut-result queue</a>", page);
        Assert.Contains("<a asp-page=\"/Inventory/Details\" asp-route-id=\"@drop.InventoryItemId\"><strong>@drop.ItemCode</strong></a>", page);
    }

    [Fact]
    public void Visible_text_says_material_hold_and_cut_result()
    {
        var page = ReadCloseoutPage("Nest.cshtml");
        var directives = new Regex(@"^@(\*.*\*@|page\b.*|model\b.*|using\b.*)$", RegexOptions.Multiline);
        var visible = Regex.Replace(directives.Replace(page.ReplaceLineEndings("\n"), ""), "<[^>]*>", " ");

        Assert.Contains("material hold", visible);
        Assert.Contains("cut result", visible);
        Assert.DoesNotContain("reservation", visible, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("closeout", visible, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("close out", visible, StringComparison.OrdinalIgnoreCase);
    }

    // ── Helpers ──

    private sealed record HoldSeed(long Id, Guid NestId, ReservationStatus Status = ReservationStatus.Approved,
        (decimal WidthIn, decimal LengthIn)[]? ExpectedDrops = null);

    private static MaterialReservation Hold(long id, ReservationStatus status = ReservationStatus.Approved,
        byte[]? rowVersion = null, (int Sequence, decimal WidthIn, decimal LengthIn)[]? expectedDrops = null) => new()
    {
        MaterialReservationId = id,
        OpenNestNestId = Nest,
        NestName = "N-100",
        Status = status,
        Equipment = ReservationEquipment.Laser,
        RowVersion = rowVersion ?? [1, 2, 3, (byte)id],
        InventoryItemId = id + 100,
        InventoryItem = new InventoryItem
        {
            InventoryItemId = id + 100,
            PublicItemCode = $"SHEET-{id}",
            MaterialSpec = new MaterialSpec { MaterialSpecId = SpecId, MaterialFamily = "Steel", DisplayName = "A36 1/4in", ThicknessIn = 0.25m, IsActive = true },
            InventoryLocation = new InventoryLocation { InventoryLocationId = ShelfId, LocationCode = "S-1", DisplayName = "Shelf 1" },
            UsableWidthIn = 48m,
            UsableLengthIn = 96m
        },
        ExpectedRemnants = expectedDrops?.Select(drop => new ExpectedRemnant
        {
            Sequence = drop.Sequence, WidthIn = drop.WidthIn, LengthIn = drop.LengthIn, SourceType = ExpectedRemainderSource.OpenNest
        }).ToList() ?? []
    };

    private static CloseoutConsumptionRequest BuildRequest(NestCutResultInput input)
    {
        Assert.True(NestCutResultRows.TryBuildRequest(input, out var request, out var error), error);
        return request!;
    }

    private static async Task<MaterialLedgerDbContext> SeedAsync(params HoldSeed[] holds)
    {
        var db = new MaterialLedgerDbContext(new DbContextOptionsBuilder<MaterialLedgerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        await SeedHoldsAsync(db, holds);
        return db;
    }

    private static async Task SeedHoldsAsync(MaterialLedgerDbContext db, HoldSeed[] holds)
    {
        var user = new AppUser { AppUserId = OperatorId, Username = "operator", DisplayName = "Operator", PasswordHash = "hash" };
        var spec = new MaterialSpec { MaterialSpecId = SpecId, MaterialFamily = "Steel", DisplayName = "A36 1/4in", ThicknessIn = 0.25m, IsActive = true };
        var shelf = new InventoryLocation { InventoryLocationId = ShelfId, LocationCode = "S-1", DisplayName = "Shelf 1", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        var dropSlot = new InventoryLocation { InventoryLocationId = DropSlotId, LocationCode = "D-2", DisplayName = "Drop rack 2", LocationType = InventoryLocationType.Bay, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        var retired = new InventoryLocation { InventoryLocationId = 9003, LocationCode = "A-0", DisplayName = "Retired shelf", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = false };
        db.AddRange(user, spec, shelf, dropSlot, retired);
        foreach (var hold in holds)
        {
            db.MaterialReservations.Add(new MaterialReservation
            {
                MaterialReservationId = hold.Id,
                OpenNestNestId = hold.NestId,
                NestName = hold.NestId == Nest ? "N-100" : "N-200",
                Status = hold.Status,
                Equipment = ReservationEquipment.Laser,
                RowVersion = [1, 2, 3, (byte)hold.Id],
                InventoryItem = new InventoryItem
                {
                    InventoryItemId = hold.Id + 100,
                    PublicItemCode = $"SHEET-{hold.Id}",
                    MaterialSpec = spec,
                    InventoryLocation = shelf,
                    ItemKind = InventoryItemKind.FullSheet,
                    Status = InventoryItemStatus.Reserved,
                    QuantityOnHand = 1,
                    UsableWidthIn = 48m,
                    UsableLengthIn = 96m,
                    ShapeClassification = ShapeClassification.Rectangular,
                    LastObservedAtUtc = DateTime.UtcNow,
                    LastObservedByUser = user
                },
                ExpectedRemnants = hold.ExpectedDrops?.Select((drop, index) => new ExpectedRemnant
                {
                    Sequence = index + 1, WidthIn = drop.WidthIn, LengthIn = drop.LengthIn, SourceType = ExpectedRemainderSource.OpenNest
                }).ToList() ?? [],
                CreatedAtUtc = DateTime.UtcNow,
                CreatedByUser = user
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    /// <summary>This page's own markup, HTML-decoded, without the layout around it (which has its own sign-out form).</summary>
    private static string PageSection(string document)
    {
        var start = document.IndexOf("<section class=\"nest-cut-results\">", StringComparison.Ordinal);
        var end = document.LastIndexOf("</section>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The page did not render its nest-cut-results section.");
        return WebUtility.HtmlDecode(document[start..end]);
    }

    private static string FieldValue(string html, string name)
    {
        var match = Regex.Match(html, $"name=\"{Regex.Escape(name)}\"[^>]*? value=\"([^\"]*)\"");
        Assert.True(match.Success, $"No value for form field {name}.");
        return match.Groups[1].Value;
    }

    /// <summary>What the browser posts back for a freshly loaded form: every sheet's inputs, unchanged.</summary>
    private static async Task<List<NestCutResultInput>> RoundTripAsync(MaterialLedgerDbContext db, ICloseoutService closeout)
    {
        var model = NewModel(db, closeout);
        await model.OnGetAsync(Nest);
        return model.Sheets.Select(x => x.Input).ToList();
    }

    private static NestModel NewModel(MaterialLedgerDbContext db, ICloseoutService closeout) => new(db, closeout)
    {
        PageContext = new PageContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, OperatorId.ToString())], "test"))
            }
        }
    };

    /// <summary>
    /// Stands in for the real service: records each call and writes the rows the page reads back
    /// (hold status, production consumption, drop items and their transactions), or throws.
    /// </summary>
    private sealed class LedgerWritingCloseoutService(MaterialLedgerDbContext db) : ICloseoutService
    {
        private long _nextId = 1000;

        public Dictionary<long, Exception> Failures { get; } = [];
        public List<(Guid CorrelationId, CloseoutConsumptionRequest Request, int ConfirmedBy)> Calls { get; } = [];

        public async Task<CloseoutResult> CloseoutConsumptionAsync(Guid correlationId, CloseoutConsumptionRequest request, int confirmedBy)
        {
            Calls.Add((correlationId, request, confirmedBy));
            if (Failures.TryGetValue(request.MaterialReservationId, out var failure))
                throw failure;

            var now = DateTime.UtcNow;
            var hold = await db.MaterialReservations.SingleAsync(x => x.MaterialReservationId == request.MaterialReservationId);
            hold.Status = request.Outcome switch
            {
                ProductionConsumptionOutcome.FullSheetReturned => ReservationStatus.ClosedReturned,
                ProductionConsumptionOutcome.NeedsReview => ReservationStatus.Exception,
                _ => ReservationStatus.ClosedConsumed
            };

            var codes = new List<string>();
            foreach (var drop in request.Remnants ?? [])
            {
                var itemId = _nextId++;
                codes.Add($"DROP-{itemId}");
                db.InventoryItems.Add(new InventoryItem
                {
                    InventoryItemId = itemId, PublicItemCode = $"DROP-{itemId}", MaterialSpecId = SpecId,
                    InventoryLocationId = drop.DestinationLocationId, ItemKind = InventoryItemKind.Drop,
                    Status = InventoryItemStatus.Available, QuantityOnHand = 1,
                    UsableWidthIn = drop.MeasuredUsableWidthIn, UsableLengthIn = drop.MeasuredUsableLengthIn,
                    ShapeClassification = ShapeClassification.Rectangular, LastObservedAtUtc = now, LastObservedBy = confirmedBy
                });
                db.MaterialTransactions.Add(new MaterialTransaction
                {
                    MaterialTransactionId = _nextId++, OccurredAtUtc = now, RecordedAtUtc = now, RecordedBy = confirmedBy,
                    TransactionType = MaterialTransactionType.RemnantCreated, InventoryItemId = itemId,
                    RelatedInventoryItemId = hold.InventoryItemId, MaterialReservationId = hold.MaterialReservationId, QuantityDelta = 1m,
                    GeometryWidthInSnapshot = drop.MeasuredUsableWidthIn, GeometryLengthInSnapshot = drop.MeasuredUsableLengthIn
                });
            }

            var primaryId = _nextId++;
            db.MaterialTransactions.Add(new MaterialTransaction
            {
                MaterialTransactionId = primaryId, OccurredAtUtc = now, RecordedAtUtc = now, RecordedBy = confirmedBy,
                TransactionType = MaterialTransactionType.Consumption, InventoryItemId = hold.InventoryItemId,
                MaterialReservationId = hold.MaterialReservationId, QuantityDelta = -1m
            });
            db.ProductionConsumptions.Add(new ProductionConsumption
            {
                ProductionConsumptionId = _nextId++, MaterialReservationId = hold.MaterialReservationId,
                PrimaryMaterialTransactionId = primaryId, ConfirmedAtUtc = now, ConfirmedBy = confirmedBy,
                Outcome = request.Outcome, Notes = request.Notes
            });
            await db.SaveChangesAsync();
            return new CloseoutResult { MaterialReservationId = hold.MaterialReservationId, Status = hold.Status, RemnantPublicItemCodes = codes };
        }
    }

    private sealed class NestPageFactory : WebApplicationFactory<Program>
    {
        private readonly string _databaseName = $"nest-cut-results-{Guid.NewGuid():N}";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<MaterialLedgerDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<MaterialLedgerDbContext>>();
                services.RemoveAll<MaterialLedgerDbContext>();
                services.AddDbContext<MaterialLedgerDbContext>(options => options.UseInMemoryDatabase(_databaseName));
                services.RemoveAll<ICloseoutService>();
                services.AddScoped<ICloseoutService>(provider => new LedgerWritingCloseoutService(provider.GetRequiredService<MaterialLedgerDbContext>()));
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthenticationHandler.TestScheme;
                    options.DefaultChallengeScheme = TestAuthenticationHandler.TestScheme;
                    options.DefaultForbidScheme = TestAuthenticationHandler.TestScheme;
                }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.TestScheme, _ => { });
            });
        }

        public HttpClient CreateOperatorClient()
        {
            var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Add(TestAuthenticationHandler.RoleHeader, "Operator");
            return client;
        }

        public async Task SeedAsync(params HoldSeed[] holds)
        {
            using var scope = Services.CreateScope();
            await SeedHoldsAsync(scope.ServiceProvider.GetRequiredService<MaterialLedgerDbContext>(), holds);
        }

        public async Task<ReservationStatus> HoldStatusAsync(long id)
        {
            using var scope = Services.CreateScope();
            var hold = await scope.ServiceProvider.GetRequiredService<MaterialLedgerDbContext>().MaterialReservations
                .AsNoTracking().SingleAsync(x => x.MaterialReservationId == id);
            return hold.Status;
        }
    }

    private sealed class TestAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string TestScheme = "NestCutResultsTest";
        public const string RoleHeader = "X-Test-Role";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers[RoleHeader].ToString();
            if (string.IsNullOrWhiteSpace(role))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, OperatorId.ToString()), new Claim(ClaimTypes.Name, "test-user"), new Claim(ClaimTypes.Role, role)],
                TestScheme);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), TestScheme)));
        }
    }

    private static string ReadCloseoutPage(string fileName) => File.ReadAllText(
        Path.Combine(RepositoryRoot, "MaterialLedger.Web", "Pages", "Closeout", fileName));

    private static string RepositoryRoot => Path.GetFullPath("../../../../", AppContext.BaseDirectory);

    private static int CountOccurrences(string value, string fragment)
    {
        var count = 0;
        var start = 0;
        while ((start = value.IndexOf(fragment, start, StringComparison.Ordinal)) >= 0)
        {
            count++;
            start += fragment.Length;
        }

        return count;
    }
}

/// <summary>
/// The same page against SQL Server and the real cut-result service. Needs MATERIALLEDGER_TEST_ADMIN_CONNECTION,
/// like every other test on <see cref="SqlServerTestDatabaseFixture"/>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class NestCutResultsSqlServerTests : IClassFixture<SqlServerTestDatabaseFixture>
{
    private readonly SqlServerTestDatabaseFixture _fixture;
    public NestCutResultsSqlServerTests(SqlServerTestDatabaseFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Post_records_a_nests_sheets_through_the_real_service_and_a_failed_sheet_leaves_the_ledger_untouched()
    {
        var nestId = Guid.NewGuid();
        int userId;
        long destinationId;
        long dropHoldId, failedHoldId, consumedHoldId;
        long failedItemId;
        long[] holdIds;
        await using (var seed = _fixture.CreateContext())
        {
            var suffix = Guid.NewGuid().ToString("N");
            var user = new AppUser { Username = $"t_{suffix}", DisplayName = "T", Role = AppUserRole.Operator, IsActive = true, PasswordHash = "x" };
            var slot = new InventoryLocation { LocationCode = $"SLOT-{suffix}"[..30], DisplayName = "Slot", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
            var destination = new InventoryLocation { LocationCode = $"DEST-{suffix}"[..30], DisplayName = "Destination", LocationType = InventoryLocationType.Bay, StorageMode = InventoryStorageMode.VerticalDropBay, IsActive = true };
            var spec = new MaterialSpec { MaterialFamily = $"Carbon Steel-{suffix}"[..30], Grade = $"A36-{suffix}"[..30], ThicknessIn = 0.25m, DisplayName = "A36 1/4in", IsActive = true };
            seed.AddRange(user, slot, destination, spec);
            await seed.SaveChangesAsync();

            var items = Enumerable.Range(0, 3).Select(_ => new InventoryItem
            {
                PublicItemCode = $"SHEET-{Guid.NewGuid():N}"[..20],
                MaterialSpecId = spec.MaterialSpecId,
                InventoryLocationId = slot.InventoryLocationId,
                ItemKind = InventoryItemKind.FullSheet,
                Status = InventoryItemStatus.Reserved,
                QuantityOnHand = 1,
                UsableWidthIn = 48m,
                UsableLengthIn = 96m,
                ShapeClassification = ShapeClassification.Rectangular,
                LastObservedAtUtc = DateTime.UtcNow,
                LastObservedBy = user.AppUserId
            }).ToList();
            seed.InventoryItems.AddRange(items);
            await seed.SaveChangesAsync();

            var holds = items.Select(item => new MaterialReservation
            {
                InventoryItemId = item.InventoryItemId,
                OpenNestNestId = nestId,
                NestName = "N-SQL",
                Equipment = ReservationEquipment.Laser,
                ReservedQuantity = 1,
                Status = ReservationStatus.Approved,
                CreatedAtUtc = DateTime.UtcNow,
                CreatedBy = user.AppUserId,
                ApprovedAtUtc = DateTime.UtcNow,
                ApprovedBy = user.AppUserId
            }).ToList();
            holds[0].ExpectedRemnants.Add(new ExpectedRemnant { Sequence = 1, WidthIn = 12.5m, LengthIn = 24m, SourceType = ExpectedRemainderSource.OpenNest });
            seed.MaterialReservations.AddRange(holds);
            await seed.SaveChangesAsync();

            // Identities of a multi-row insert are not promised in list order, so every sheet is found by its own id.
            userId = user.AppUserId;
            destinationId = destination.InventoryLocationId;
            dropHoldId = holds[0].MaterialReservationId;
            failedHoldId = holds[1].MaterialReservationId;
            consumedHoldId = holds[2].MaterialReservationId;
            failedItemId = holds[1].InventoryItemId;
            holdIds = [dropHoldId, failedHoldId, consumedHoldId];
        }

        // First submit: a drop, a drop sent to a slot that does not exist, and a fully consumed sheet.
        List<NestCutResultInput> retry;
        await using (var db = _fixture.CreateContext())
        {
            var form = NewModel(db, userId);
            await form.OnGetAsync(nestId);
            var rows = form.Sheets.Select(x => x.Input).ToList();
            Assert.Equal(holdIds.Order(), rows.Select(x => x.MaterialReservationId));
            Assert.All(rows, row => Assert.Null(row.Outcome));
            var dropRow = rows.Single(x => x.MaterialReservationId == dropHoldId);
            Assert.Equal(12.5m, Assert.Single(dropRow.Remnants).MeasuredUsableWidthIn);
            dropRow.Outcome = ProductionConsumptionOutcome.UsableDropCreated;
            dropRow.Remnants[0].DestinationLocationId = destinationId;
            var failingRow = rows.Single(x => x.MaterialReservationId == failedHoldId);
            failingRow.Outcome = ProductionConsumptionOutcome.UsableDropCreated;
            failingRow.Remnants = [new CloseoutRemnantInput { MeasuredUsableWidthIn = 10m, MeasuredUsableLengthIn = 20m, DestinationLocationId = long.MaxValue }];
            rows.Single(x => x.MaterialReservationId == consumedHoldId).Outcome = ProductionConsumptionOutcome.AllConsumed;
            var model = NewModel(db, userId);
            model.Rows = rows;

            await model.OnPostAsync(nestId);

            Assert.Equal("N-SQL", model.NestName);
            var dropSheet = Sheet(model, dropHoldId);
            var failedSheet = Sheet(model, failedHoldId);
            var consumedSheet = Sheet(model, consumedHoldId);
            var drop = Assert.Single(dropSheet.Recorded!.Drops);
            Assert.StartsWith("DROP-", drop.ItemCode);
            Assert.Equal("12.5 × 24 in", drop.Size);
            Assert.False(failedSheet.IsRecorded);
            Assert.Contains("does not exist", failedSheet.Error);
            Assert.Equal(ProductionConsumptionOutcome.AllConsumed, consumedSheet.Recorded!.Outcome);
            Assert.Equal("Recorded 2 cut results. 1 sheet is still open.", model.Confirmation);
            retry = model.Sheets.Select(x => x.Input).ToList();
        }

        await using (var check = _fixture.CreateContext())
        {
            var failedItem = await check.InventoryItems.AsNoTracking().SingleAsync(x => x.InventoryItemId == failedItemId);
            Assert.Equal(1m, failedItem.QuantityOnHand);
            Assert.Equal(InventoryItemStatus.Reserved, failedItem.Status);
            Assert.Equal(ReservationStatus.Approved, (await check.MaterialReservations.AsNoTracking().SingleAsync(x => x.MaterialReservationId == failedHoldId)).Status);
            Assert.False(await check.MaterialTransactions.AnyAsync(x => x.MaterialReservationId == failedHoldId));
            Assert.Equal(2, await check.ProductionConsumptions.CountAsync(x => holdIds.Contains(x.MaterialReservationId)));
        }

        // Second submit of the re-rendered form: only the failed sheet is sent to the service again.
        await using (var db = _fixture.CreateContext())
        {
            retry.Single(x => x.MaterialReservationId == failedHoldId).Outcome = ProductionConsumptionOutcome.FullSheetReturned;
            var model = NewModel(db, userId);
            model.Rows = retry;

            await model.OnPostAsync(nestId);

            Assert.All(model.Sheets, sheet => Assert.True(sheet.IsRecorded));
            Assert.All(model.Sheets, sheet => Assert.False(sheet.Recorded!.AlreadyRecorded));
            Assert.Equal(ProductionConsumptionOutcome.FullSheetReturned, Sheet(model, failedHoldId).Recorded!.Outcome);
            Assert.True(model.AllRecorded);
            Assert.Equal("Recorded 1 cut result. No sheet of this nest is still waiting for a cut result.", model.Confirmation);
        }

        await using (var check = _fixture.CreateContext())
        {
            Assert.Equal(3, await check.ProductionConsumptions.CountAsync(x => holdIds.Contains(x.MaterialReservationId)));
            Assert.Equal(ReservationStatus.ClosedReturned, (await check.MaterialReservations.AsNoTracking().SingleAsync(x => x.MaterialReservationId == failedHoldId)).Status);
        }
    }

    private static NestCutResultRow Sheet(NestModel model, long holdId) =>
        model.Sheets.Single(x => x.Input.MaterialReservationId == holdId);

    private static NestModel NewModel(MaterialLedgerDbContext db, int userId) => new(db, new CloseoutService(db, new OperationLogGuard(db)))
    {
        PageContext = new PageContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"))
            }
        }
    };
}
