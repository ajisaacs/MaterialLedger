using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Closeout;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Pages.Closeout;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

public sealed class CloseoutPresentationTests
{
    [Fact]
    public void Queue_uses_cut_result_vocabulary_with_work_material_and_location_context()
    {
        var page = ReadCloseoutPage("Index.cshtml");

        Assert.Contains("<h1>Record cut result</h1>", page);
        Assert.Contains("<th>Material</th>", page);
        Assert.Contains("<th>Location</th>", page);
        Assert.Contains("<th>Work reference</th>", page);
        Assert.Contains("Record cut result", page);
        Assert.DoesNotContain("Pending", page);
        Assert.DoesNotContain("StartJob", page);
        Assert.DoesNotContain("Close material", page);
    }

    [Fact]
    public void Detail_uses_one_accessible_outcome_decision_form()
    {
        var page = ReadCloseoutPage("Details.cshtml");

        Assert.Contains("After the cut, what remains?", page);
        Assert.Equal(1, CountOccurrences(page, "<form"));
        Assert.Equal(4, CountOccurrences(page, "name=\"Outcome\""));
        Assert.Contains("type=\"radio\"", page);
        Assert.Equal(1, CountOccurrences(page, "type=\"submit\""));
        Assert.Contains("action=\"?handler=Closeout\"", page);
        Assert.Equal(1, CountOccurrences(page, "@Html.AntiForgeryToken()"));
    }

    [Fact]
    public void Detail_discloses_drop_measurements_only_for_the_drop_outcome()
    {
        var page = ReadCloseoutPage("Details.cshtml");

        Assert.Contains("data-outcome=\"UsableDropCreated\"", page);
        Assert.Contains("class=\"closeout-drop-fields\"", page);
        Assert.Contains("Record every usable rectangular drop", page);
        Assert.Contains("Measured usable width", page);
        Assert.Contains("Measured usable length", page);
        Assert.Contains("Destination slot", page);
        Assert.Contains(".closeout-decision:has(#outcome-drop:checked) .closeout-drop-fields", ReadAppCss());
    }

    [Fact]
    public void Detail_allows_operator_to_add_multiple_measured_drops_before_recording_the_cut_result()
    {
        var page = ReadCloseoutPage("Details.cshtml");

        Assert.Contains("name=\"Remnants[@index].MeasuredUsableWidthIn\"", page);
        Assert.Contains("name=\"Remnants[@index].MeasuredUsableLengthIn\"", page);
        Assert.Contains("name=\"Remnants[@index].DestinationLocationId\"", page);
        Assert.Contains("sizes are prefilled", page);
        Assert.Contains("id=\"add-remnant\"", page);
        Assert.Contains("Add another drop", page);
    }

    [Fact]
    public async Task Detail_get_prefills_every_expected_drop_so_the_operator_can_accept_or_adjust_it()
    {
        await using var db = CreateDb();
        await AddReservationAsync(db, 42, expectedDrops: [(12.5m, 24m), (8m, 16.25m)]);
        var model = NewDetailsModel(db, new RecordingCloseoutService());

        var action = await model.OnGetAsync(42);

        Assert.IsType<PageResult>(action);
        Assert.Equal(ProductionConsumptionOutcome.UsableDropCreated, model.Outcome);
        Assert.Collection(model.Remnants,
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
    public void Dispatcher_preserves_server_side_closeout_safety()
    {
        var pageModel = ReadCloseoutPage("Details.cshtml.cs");

        Assert.Contains("[BindProperty] public ProductionConsumptionOutcome? Outcome", pageModel);
        Assert.Contains("OnPostCloseoutAsync", pageModel);
        Assert.Contains("CloseoutConsumptionAsync(CorrelationId, request, userId)", pageModel);
        Assert.Contains("Convert.FromBase64String(ExpectedRowVersionBase64)", pageModel);
        Assert.Contains("RedirectToPage(\"Success\"", pageModel);
    }

    [Theory]
    [InlineData(ProductionConsumptionOutcome.AllConsumed)]
    [InlineData(ProductionConsumptionOutcome.FullSheetReturned)]
    [InlineData(ProductionConsumptionOutcome.UsableDropCreated)]
    [InlineData(ProductionConsumptionOutcome.NeedsReview)]
    public async Task Closeout_dispatcher_sends_bound_outcome_request_and_uses_success_prg(ProductionConsumptionOutcome outcome)
    {
        await using var db = CreateDb();
        var closeout = new RecordingCloseoutService();
        var model = NewDetailsModel(db, closeout);
        var correlationId = Guid.NewGuid();
        var rowVersion = new byte[] { 1, 2, 3, 4 };
        model.Status = ReservationStatus.AwaitingCloseout;
        model.Equipment = ReservationEquipment.Laser;
        model.CorrelationId = correlationId;
        model.ExpectedRowVersionBase64 = Convert.ToBase64String(rowVersion);
        model.Outcome = outcome;
        model.MeasuredUsableWidthIn = outcome == ProductionConsumptionOutcome.UsableDropCreated ? 12m : null;
        model.MeasuredUsableLengthIn = outcome == ProductionConsumptionOutcome.UsableDropCreated ? 24m : null;
        model.DestinationLocationId = outcome == ProductionConsumptionOutcome.UsableDropCreated ? 99 : null;
        model.Notes = "operator note";

        var action = await model.OnPostCloseoutAsync(42);

        var redirect = Assert.IsType<RedirectToPageResult>(action);
        Assert.Equal("Success", redirect.PageName);
        Assert.Equal(42L, redirect.RouteValues!["id"]);
        Assert.Equal(ReservationStatus.AwaitingCloseout, redirect.RouteValues["Status"]);
        Assert.Equal(ReservationEquipment.Laser, redirect.RouteValues["Equipment"]);
        Assert.Equal(correlationId, closeout.CloseoutCorrelationId);
        var request = Assert.IsType<CloseoutConsumptionRequest>(closeout.CloseoutRequest);
        Assert.Equal(42L, request.MaterialReservationId);
        Assert.Equal(rowVersion, request.ExpectedRowVersion);
        Assert.Equal(outcome, request.Outcome);
        Assert.Equal(model.MeasuredUsableWidthIn, request.MeasuredUsableWidthIn);
        Assert.Equal(model.MeasuredUsableLengthIn, request.MeasuredUsableLengthIn);
        Assert.Equal(model.DestinationLocationId, request.DestinationLocationId);
        Assert.Equal("operator note", request.Notes);
    }

    [Fact]
    public async Task Closeout_dispatcher_returns_page_with_concurrency_error()
    {
        await using var db = CreateDb();
        await AddReservationAsync(db, 42);
        var closeout = new RecordingCloseoutService
        {
            CloseoutException = new ReservationConcurrencyException("stale row version")
        };
        var model = NewDetailsModel(db, closeout);
        model.Status = ReservationStatus.AwaitingCloseout;
        model.Equipment = ReservationEquipment.Laser;
        model.CorrelationId = Guid.NewGuid();
        model.ExpectedRowVersionBase64 = Convert.ToBase64String([1, 2, 3, 4]);
        model.Outcome = ProductionConsumptionOutcome.AllConsumed;

        var action = await model.OnPostCloseoutAsync(42);

        Assert.IsType<PageResult>(action);
        Assert.Equal("stale row version", model.Error);
        Assert.NotNull(model.Reservation);
        Assert.NotEqual(Guid.Empty, model.CorrelationId);
        Assert.Equal(ReservationStatus.AwaitingCloseout, model.Status);
        Assert.Equal(ReservationEquipment.Laser, model.Equipment);
    }

    [Fact]
    public async Task Closeout_dispatcher_malformed_row_version_reloads_page_with_queue_filters()
    {
        await using var db = CreateDb();
        await AddReservationAsync(db, 42, ReservationStatus.AwaitingCloseout, ReservationEquipment.Laser);
        var closeout = new RecordingCloseoutService();
        var model = NewDetailsModel(db, closeout);
        model.Status = ReservationStatus.AwaitingCloseout;
        model.Equipment = ReservationEquipment.Laser;
        model.CorrelationId = Guid.NewGuid();
        model.ExpectedRowVersionBase64 = "not valid base64!";
        model.Outcome = ProductionConsumptionOutcome.AllConsumed;

        var action = await model.OnPostCloseoutAsync(42);

        Assert.IsType<PageResult>(action);
        Assert.NotNull(model.Error);
        Assert.NotNull(model.Reservation);
        Assert.Equal(ReservationStatus.AwaitingCloseout, model.Status);
        Assert.Equal(ReservationEquipment.Laser, model.Equipment);
        Assert.Null(closeout.CloseoutRequest);
    }


    [Fact]
    public void Closeout_navigation_posts_and_links_queue_filters()
    {
        var index = ReadCloseoutPage("Index.cshtml");
        var details = ReadCloseoutPage("Details.cshtml");

        Assert.Contains("asp-route-Status=\"@Model.Status\"", index);
        Assert.Contains("asp-route-Equipment=\"@Model.Equipment\"", index);
        Assert.Contains("[BindProperty(SupportsGet = true)] public ReservationStatus? Status", ReadCloseoutPage("Details.cshtml.cs"));
        Assert.Contains("asp-route-Status=\"@Model.Status\"", details);
        Assert.Contains("asp-route-Equipment=\"@Model.Equipment\"", details);
    }

    [Fact]
    public void Success_page_uses_material_hold_and_cut_result_wording_and_keeps_the_drop_label_output()
    {
        var page = ReadCloseoutPage("Success.cshtml");
        var model = ReadCloseoutPage("Success.cshtml.cs");

        Assert.Contains("<h1>Cut result recorded</h1>", page);
        Assert.Equal(2, CountOccurrences(page, "<p class=\"eyebrow\">Cut result</p>"));
        Assert.DoesNotContain("closeout<", page, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Material hold @Model.ReservationId", page);
        Assert.Contains("@Model.ItemCode", page);
        Assert.DoesNotContain("Reservation @Model", page);
        Assert.DoesNotContain("closed out", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("closeout list", page, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("New drop item code:", page);
        Assert.Contains("<a asp-page=\"/Inventory/Details\" asp-route-id=\"@Model.RemnantItemId\"><strong>@Model.RemnantCode</strong></a>", page);
        Assert.Contains("QR payload for a printed label: <code>@Model.RemnantCode</code>", page);
        Assert.Contains("<a asp-page=\"Index\" asp-route-Status=\"@Model.Status\" asp-route-Equipment=\"@Model.Equipment\">Back to cut-result queue</a>", page);
        Assert.Contains("asp-page=\"/Index\">Back to workboard</a>", page);
        Assert.Contains("[BindProperty(SupportsGet = true)] public ReservationStatus? Status", model);
        Assert.Contains("[BindProperty(SupportsGet = true)] public ReservationEquipment? Equipment", model);
    }

    [Fact]
    public void Success_page_reports_the_nests_open_holds_and_links_the_nest_and_its_remaining_cut_results()
    {
        var page = ReadCloseoutPage("Success.cshtml");

        Assert.Matches(@"@if \(Model\.NestId is not null\)[\s\S]*@if \(Model\.CutResultNeededCount > 0\)", page);
        Assert.Contains("1 material hold for this nest still needs a cut result.", page);
        Assert.Contains("material holds for this nest still need a cut result.", page);
        Assert.Contains("1 material hold for this nest is still waiting for approval.", page);
        Assert.Contains("material holds for this nest are still waiting for approval.", page);
        Assert.Matches(@"@if \(Model\.OpenNestHoldCount == 0\)\s*\{\s*<p>No material holds for this nest are still open\.</p>", page);
        // The link to the nest's cut-result page sits inside the "needs a cut result" block only: a nest whose
        // remaining holds are all still proposed has nothing to record yet.
        var remainingLink = page.IndexOf(
            "asp-page=\"/Closeout/Nest\" asp-route-nestId=\"@Model.NestId\">Record the remaining cut results for this nest</a>", StringComparison.Ordinal);
        Assert.InRange(remainingLink,
            page.IndexOf("@if (Model.CutResultNeededCount > 0)", StringComparison.Ordinal),
            page.IndexOf("@if (Model.AwaitingApprovalCount > 0)", StringComparison.Ordinal));
        Assert.DoesNotContain("@if (Model.OpenNestHoldCount > 0)", page);
        Assert.Equal(1, CountOccurrences(page, "asp-page=\"/Closeout/Nest\""));
        Assert.Contains("asp-page=\"/Nests/Details\" asp-route-id=\"@Model.NestId\">Back to nest</a>", page);
        Assert.Contains("NestOpenHoldQueryService.OpenStatuses", ReadCloseoutPage("Success.cshtml.cs"));
    }

    [Fact]
    public async Task Success_get_counts_the_holds_of_the_nest_that_are_still_open()
    {
        await using var db = CreateDb();
        var nestId = Guid.NewGuid();
        await AddNestHoldsAsync(db, nestId, "ON-NEST-7",
            (42, ReservationStatus.ClosedConsumed), (43, ReservationStatus.Proposed), (44, ReservationStatus.Approved),
            (45, ReservationStatus.AwaitingCloseout), (46, ReservationStatus.Released), (47, ReservationStatus.Exception));
        await AddNestHoldsAsync(db, Guid.NewGuid(), "OTHER-NEST", (50, ReservationStatus.Approved));
        var model = NewSuccessModel(db);
        model.Status = ReservationStatus.Approved;
        model.Equipment = ReservationEquipment.Laser;

        await model.OnGetAsync(42, "DROP-9", 900);

        Assert.True(model.HoldFound);
        Assert.Equal(42, model.ReservationId);
        Assert.Equal("SHEET-42", model.ItemCode);
        Assert.Equal(nestId, model.NestId);
        Assert.Equal("ON-NEST-7", model.NestName);
        Assert.Equal(2, model.CutResultNeededCount);
        Assert.Equal(1, model.AwaitingApprovalCount);
        Assert.Equal(3, model.OpenNestHoldCount);
        Assert.Equal("DROP-9", model.RemnantCode);
        Assert.Equal(900, model.RemnantItemId);
        Assert.Equal(ReservationStatus.Approved, model.Status);
        Assert.Equal(ReservationEquipment.Laser, model.Equipment);
    }

    [Fact]
    public async Task Success_get_offers_no_cut_results_to_record_when_the_nests_remaining_holds_are_only_proposed()
    {
        await using var db = CreateDb();
        var nestId = Guid.NewGuid();
        await AddNestHoldsAsync(db, nestId, "ON-NEST-7",
            (42, ReservationStatus.ClosedConsumed), (43, ReservationStatus.ClosedReturned), (44, ReservationStatus.Proposed));
        var model = NewSuccessModel(db);

        await model.OnGetAsync(42, null, null);

        Assert.Equal(nestId, model.NestId);
        Assert.Equal(0, model.CutResultNeededCount);
        Assert.Equal(1, model.AwaitingApprovalCount);
        Assert.Equal(1, model.OpenNestHoldCount);
    }

    [Fact]
    public async Task Success_get_reports_no_open_holds_once_the_last_hold_of_the_nest_is_done()
    {
        await using var db = CreateDb();
        var nestId = Guid.NewGuid();
        await AddNestHoldsAsync(db, nestId, "ON-NEST-7", (42, ReservationStatus.ClosedConsumed), (43, ReservationStatus.ClosedReturned));
        var model = NewSuccessModel(db);

        await model.OnGetAsync(42, null, null);

        Assert.Equal(nestId, model.NestId);
        Assert.Equal(0, model.CutResultNeededCount);
        Assert.Equal(0, model.AwaitingApprovalCount);
        Assert.Equal(0, model.OpenNestHoldCount);
    }

    [Fact]
    public async Task Success_get_shows_no_nest_progress_for_a_hold_that_has_no_nest()
    {
        await using var db = CreateDb();
        await AddNestHoldsAsync(db, null, null, (42, ReservationStatus.ClosedConsumed), (43, ReservationStatus.Approved));
        var model = NewSuccessModel(db);

        await model.OnGetAsync(42, null, null);

        Assert.True(model.HoldFound);
        Assert.Equal("SHEET-42", model.ItemCode);
        Assert.Null(model.NestId);
        Assert.Equal(0, model.OpenNestHoldCount);
    }

    [Fact]
    public async Task Success_get_for_a_hold_that_does_not_exist_renders_without_hold_or_nest_details()
    {
        await using var db = CreateDb();
        var model = NewSuccessModel(db);

        await model.OnGetAsync(999, "DROP-9", null);

        Assert.False(model.HoldFound);
        Assert.Equal(999, model.ReservationId);
        Assert.Null(model.ItemCode);
        Assert.Null(model.NestId);
        Assert.Equal(0, model.OpenNestHoldCount);
        Assert.Equal("DROP-9", model.RemnantCode);
        var page = ReadCloseoutPage("Success.cshtml");
        Assert.Matches(@"@if \(Model\.HoldFound\)[\s\S]*else\s*\{[\s\S]*<p class=\""form-error\"" role=\""alert\"">Material hold @Model\.ReservationId does not exist", page);
    }

    private static SuccessModel NewSuccessModel(MaterialLedgerDbContext db) =>
        new(db) { PageContext = NewPageContext() };

    private static async Task AddNestHoldsAsync(MaterialLedgerDbContext db, Guid? nestId, string? nestName,
        params (long Id, ReservationStatus Status)[] holds)
    {
        var user = await db.AppUsers.FindAsync(7)
            ?? new AppUser { AppUserId = 7, Username = "operator", DisplayName = "Operator", PasswordHash = "hash" };
        var spec = await db.MaterialSpecs.FindAsync(1L)
            ?? new MaterialSpec { MaterialSpecId = 1, MaterialFamily = "Steel", DisplayName = "Steel", ThicknessIn = 0.25m, IsActive = true };
        var location = await db.InventoryLocations.FindAsync(1L)
            ?? new InventoryLocation { InventoryLocationId = 1, LocationCode = "S-1", DisplayName = "Shelf 1", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        foreach (var (id, status) in holds)
        {
            db.MaterialReservations.Add(new MaterialReservation
            {
                MaterialReservationId = id,
                InventoryItem = new InventoryItem
                {
                    InventoryItemId = id,
                    PublicItemCode = $"SHEET-{id}",
                    MaterialSpec = spec,
                    InventoryLocation = location,
                    ItemKind = InventoryItemKind.FullSheet,
                    Status = InventoryItemStatus.Reserved,
                    QuantityOnHand = 1,
                    ShapeClassification = ShapeClassification.Rectangular,
                    LastObservedAtUtc = DateTime.UtcNow,
                    LastObservedByUser = user
                },
                Status = status,
                Equipment = ReservationEquipment.Laser,
                OpenNestNestId = nestId,
                NestName = nestName,
                CreatedAtUtc = DateTime.UtcNow,
                CreatedByUser = user
            });
        }
        await db.SaveChangesAsync();
    }

    private static MaterialLedgerDbContext CreateDb() => new(new DbContextOptionsBuilder<MaterialLedgerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private static DetailsModel NewDetailsModel(MaterialLedgerDbContext db, ICloseoutService closeout) =>
        new(db, closeout) { PageContext = NewPageContext() };


    private static PageContext NewPageContext()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "7")], "test"))
        };
        return new PageContext { HttpContext = context };
    }

    private static async Task AddReservationAsync(MaterialLedgerDbContext db, long id,
        ReservationStatus status = ReservationStatus.Approved, ReservationEquipment equipment = ReservationEquipment.Laser,
        IReadOnlyList<(decimal WidthIn, decimal LengthIn)>? expectedDrops = null)
    {
        var user = new AppUser { AppUserId = 7, Username = "operator", DisplayName = "Operator", PasswordHash = "hash" };
        var spec = new MaterialSpec { MaterialSpecId = 1, MaterialFamily = "Steel", DisplayName = "Steel", ThicknessIn = 0.25m, IsActive = true };
        var location = new InventoryLocation { InventoryLocationId = 1, LocationCode = "S-1", DisplayName = "Shelf 1", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        var item = new InventoryItem
        {
            InventoryItemId = 1,
            PublicItemCode = "SHEET-1",
            MaterialSpec = spec,
            InventoryLocation = location,
            ItemKind = InventoryItemKind.FullSheet,
            Status = InventoryItemStatus.Reserved,
            QuantityOnHand = 1,
            ShapeClassification = ShapeClassification.Rectangular,
            LastObservedAtUtc = DateTime.UtcNow,
            LastObservedByUser = user
        };
        db.MaterialReservations.Add(new MaterialReservation
        {
            MaterialReservationId = id,
            InventoryItem = item,
            Status = status,
            Equipment = equipment,
            ExpectedRemnants = expectedDrops?.Select((drop, index) => new ExpectedRemnant
            {
                Sequence = index + 1,
                WidthIn = drop.WidthIn,
                LengthIn = drop.LengthIn,
                SourceType = ExpectedRemainderSource.Manual
            }).ToList() ?? [],
            CreatedAtUtc = DateTime.UtcNow,
            CreatedByUser = user
        });
        await db.SaveChangesAsync();
    }

    private sealed class RecordingCloseoutService : ICloseoutService
    {
        public Exception? CloseoutException { get; init; }
        public Guid CloseoutCorrelationId { get; private set; }
        public CloseoutConsumptionRequest? CloseoutRequest { get; private set; }


        public Task<CloseoutResult> CloseoutConsumptionAsync(Guid correlationId, CloseoutConsumptionRequest request, int confirmedBy)
        {
            if (CloseoutException is not null) throw CloseoutException;
            CloseoutCorrelationId = correlationId;
            CloseoutRequest = request;
            return Task.FromResult(new CloseoutResult { MaterialReservationId = request.MaterialReservationId, Status = ReservationStatus.ClosedConsumed });
        }
    }

    private static string ReadCloseoutPage(string fileName) => File.ReadAllText(
        Path.Combine(RepositoryRoot, "MaterialLedger.Web", "Pages", "Closeout", fileName));

    private static string ReadAppCss() => CssTestHelper.ReadEffectiveAppCss();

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
