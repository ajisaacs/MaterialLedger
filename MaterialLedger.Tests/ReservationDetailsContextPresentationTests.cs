using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Pages.Reservations;
using MaterialLedger.Web.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ClosingWorkReference = MaterialLedger.Web.Pages.Shared.ReservationWorkReference;

namespace MaterialLedger.Tests;

public sealed class ReservationDetailsContextPresentationTests
{
    [Fact]
    public void Queue_to_details_and_details_forms_keep_active_queue_scope()
    {
        var index = ReadReservationPage("Index.cshtml");
        var details = ReadReservationPage("Details.cshtml");
        var model = ReadReservationPage("Details.cshtml.cs");

        Assert.Matches(@"asp-page=\""Details\""\s+asp-route-id=\""@row\.Reservation\.MaterialReservationId\""\s+asp-route-Status=\""@Model\.Status\""\s+asp-route-Equipment=\""@Model\.Equipment\"">Review approval", index);
        Assert.Contains("[BindProperty(SupportsGet = true)] public ReservationStatus? Status", model);
        Assert.Contains("[BindProperty(SupportsGet = true)] public ReservationEquipment? Equipment", model);
        Assert.Contains("ReservationWorkReference.Describe(reservation)", ReadReservationPage("Index.cshtml.cs"));
        Assert.Contains("ReservationWorkReference.Describe(Model.Reservation)", details);
        Assert.Equal(2, CountOccurrences(details, "asp-for=\"Status\""));
        Assert.Equal(2, CountOccurrences(details, "asp-for=\"Equipment\""));
        Assert.Contains("asp-route-Status=\"@Model.Status\"", details);
        Assert.Contains("asp-route-Equipment=\"@Model.Equipment\"", details);
    }

    [Theory]
    [InlineData("JOB-42", "DWG-9", "B", "2026: nest-1", "Job JOB-42")]
    [InlineData(null, "DWG-9", "B", "2026: nest-1", "Drawing DWG-9 rev B")]
    [InlineData(null, null, null, "2026: nest-1", "Nest 2026: nest-1")]
    [InlineData(null, null, null, null, "Unassigned material hold")]
    public void Work_reference_uses_the_queue_priority_for_every_supported_reference_type(
        string? jobId, string? drawingId, string? revision, string? nestName, string expected)
    {
        var reservation = new MaterialReservation
        {
            ShopOpsJobId = jobId,
            DrawingId = drawingId,
            DrawingRevision = revision,
            NestName = nestName
        };

        Assert.Equal(expected, ReservationWorkReference.Describe(reservation));
    }

    [Theory]
    [InlineData("JOB-42", "DWG-9", "Job JOB-42")]
    [InlineData(null, "DWG-9", "Drawing DWG-9")]
    [InlineData(null, null, "Nest ON-NEST-7")]
    public void Work_reference_shows_the_opennest_nest_name_after_job_and_drawing(string? jobId, string? drawingId, string expected)
    {
        var reservation = new MaterialReservation
        {
            ShopOpsJobId = jobId,
            DrawingId = drawingId,
            OpenNestNestId = Guid.Parse("6f9a1c1e-3c55-4d7e-9b0e-2a4f1d2c3b4a"),
            NestName = "ON-NEST-7"
        };

        Assert.Equal(expected, ReservationWorkReference.Describe(reservation));
    }

    [Fact]
    public void Closeout_work_reference_shows_the_nest_name_for_opennest_and_legacy_holds()
    {
        Assert.Equal("ON-NEST-7", ClosingWorkReference.Describe(new MaterialReservation { OpenNestNestId = Guid.NewGuid(), NestName = "ON-NEST-7" }));
        Assert.Equal("LEGACY 2026: nest-1", ClosingWorkReference.Describe(new MaterialReservation { NestName = "LEGACY 2026: nest-1" }));
    }

    [Fact]
    public void Nest_link_points_at_the_opennest_nest_page_only_for_opennest_holds()
    {
        var nestId = Guid.Parse("6f9a1c1e-3c55-4d7e-9b0e-2a4f1d2c3b4a");

        Assert.Equal("~/Nests/6f9a1c1e-3c55-4d7e-9b0e-2a4f1d2c3b4a", ReservationWorkReference.NestPath(new MaterialReservation { OpenNestNestId = nestId, NestName = "ON-NEST-7" }));
        Assert.Null(ReservationWorkReference.NestPath(new MaterialReservation { NestName = "LEGACY 2026: nest-1" }));
        Assert.Null(ReservationWorkReference.NestPath(new MaterialReservation()));
    }

    [Fact]
    public void Details_links_opennest_holds_to_the_nest_page_and_shows_legacy_holds_as_text()
    {
        var details = ReadReservationPage("Details.cshtml");

        Assert.Contains("ReservationWorkReference.NestPath(Model.Reservation)", details);
        Assert.DoesNotContain("href=\"@Url.Content(nestPath)\"", details);
        Assert.Contains("@Model.Reservation.NestName", details);
        Assert.Contains("asp-page=\"/Nests/Details\" asp-route-id=\"@Model.Reservation.OpenNestNestId\"", details);
        Assert.Contains("@(Model.Reservation.NestName ?? \"Not recorded\")", details);
        Assert.DoesNotContain("PEP", details, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Details_offers_a_visible_way_back_to_the_nest_next_to_the_back_to_holds_link()
    {
        var details = ReadReservationPage("Details.cshtml");
        const string nestLink = "asp-page=\"/Nests/Details\" asp-route-id=\"@Model.Reservation.OpenNestNestId\"";

        Assert.Equal(2, CountOccurrences(details, nestLink));
        Assert.Matches(
            @"@if \(Model\.Reservation\.OpenNestNestId is not null\)\s*\{\s*<p><a asp-page=\""/Nests/Details\"" asp-route-id=\""@Model\.Reservation\.OpenNestNestId\"">Back to nest @Model\.Reservation\.NestName</a></p>\s*\}\s*<p><a asp-page=\""Index\""[^>]*>Back to material holds</a></p>",
            details);
        Assert.True(
            details.IndexOf("Back to nest", StringComparison.Ordinal) > details.IndexOf("</details>", StringComparison.Ordinal),
            "The visible nest link must sit outside the Additional traceability disclosure.");
    }

    [Fact]
    public void Details_links_the_cut_result_form_for_the_roles_that_record_cut_results()
    {
        var details = ReadReservationPage("Details.cshtml");
        var model = ReadReservationPage("Details.cshtml.cs");

        Assert.Matches(
            @"@if \(Model\.CanRecordCutResult\)\s*\{\s*<p><a class=\""button button-primary\"" asp-page=\""/Closeout/Details\"" asp-route-id=\""@Model\.Reservation\.MaterialReservationId\"">Record cut result</a></p>",
            details);
        Assert.Contains("ReservationStatus.Approved or ReservationStatus.AwaitingCloseout", model);
        Assert.Contains("User.IsInRole(\"Operator\") || User.IsInRole(\"Manager\")", model);
    }

    [Theory]
    [InlineData("Operator", ReservationStatus.Approved, true)]
    [InlineData("Operator", ReservationStatus.AwaitingCloseout, true)]
    [InlineData("Manager", ReservationStatus.Approved, true)]
    [InlineData("Manager", ReservationStatus.AwaitingCloseout, true)]
    [InlineData("Programmer", ReservationStatus.Approved, false)]
    [InlineData("Operator", ReservationStatus.Proposed, false)]
    [InlineData("Manager", ReservationStatus.Released, false)]
    [InlineData("Operator", ReservationStatus.ClosedConsumed, false)]
    public async Task Record_cut_result_is_offered_only_for_cuttable_holds_and_cut_result_roles(
        string role, ReservationStatus status, bool expected)
    {
        await using var db = CreateDb();
        await AddReservationAsync(db, 42, status);
        var model = new DetailsModel(db, new RecordingReservationService()) { PageContext = NewPageContext(role) };

        var action = await model.OnGetAsync(42);

        Assert.IsType<PageResult>(action);
        Assert.Equal(expected, model.CanRecordCutResult);
    }

    [Fact]
    public void Details_confirms_approve_and_release_with_a_page_local_success_message()
    {
        var details = ReadReservationPage("Details.cshtml");
        var model = ReadReservationPage("Details.cshtml.cs");

        Assert.Matches(
            @"@if \(TempData\[\""HoldMessage\""\] is string holdMessage\)\s*\{\s*<p class=\""alert-success\"" role=\""status\"">@holdMessage</p>",
            details);
        Assert.Contains("TempData[\"HoldMessage\"] = successMessage;", model);
        Assert.DoesNotContain("TempData[\"Message\"]", details);
        Assert.DoesNotContain("TempData[\"Message\"]", model);
    }

    [Fact]
    public void Release_hold_asks_for_confirmation_before_submitting_and_approve_does_not()
    {
        var details = ReadReservationPage("Details.cshtml");

        Assert.Matches(
            @"<form method=\""post\"" action=\""\?handler=Release\""\s+data-confirm=\""Release this hold\?[^\""]+\"" onsubmit=\""return confirm\(this\.dataset\.confirm\)\"">",
            details);
        Assert.Equal(1, CountOccurrences(details, "data-confirm="));
        Assert.Contains("<form method=\"post\" action=\"?handler=Approve\">", details);
    }

    [Theory]
    [InlineData("Approve", "Hold approved — ready for cutting.")]
    [InlineData("Release", "Hold released — the material is available again.")]
    public async Task Approval_handlers_preserve_queue_scope_on_success_prg(string operation, string expectedMessage)
    {
        await using var db = CreateDb();
        var service = new RecordingReservationService();
        var model = NewDetailsModel(db, service);
        model.Status = ReservationStatus.Proposed;
        model.Equipment = ReservationEquipment.Laser;
        model.CorrelationId = Guid.NewGuid();
        model.ExpectedRowVersionBase64 = Convert.ToBase64String([1, 2, 3]);

        var action = operation == "Approve"
            ? await model.OnPostApproveAsync(42)
            : await model.OnPostReleaseAsync(42);

        var redirect = Assert.IsType<RedirectToPageResult>(action);
        Assert.Equal("Details", redirect.PageName);
        Assert.Equal(42L, redirect.RouteValues!["id"]);
        Assert.Equal(ReservationStatus.Proposed, redirect.RouteValues["Status"]);
        Assert.Equal(ReservationEquipment.Laser, redirect.RouteValues["Equipment"]);
        Assert.Equal(expectedMessage, model.TempData["HoldMessage"]);
        Assert.False(model.TempData.ContainsKey("Message"));
    }

    [Theory]
    [InlineData("Approve")]
    [InlineData("Release")]
    public async Task Approval_handlers_keep_queue_scope_when_malformed_row_version_reloads_page(string operation)
    {
        await using var db = CreateDb();
        await AddReservationAsync(db, 42);
        var service = new RecordingReservationService();
        var model = NewDetailsModel(db, service);
        model.Status = ReservationStatus.Proposed;
        model.Equipment = ReservationEquipment.Laser;
        model.CorrelationId = Guid.NewGuid();
        model.ExpectedRowVersionBase64 = "not valid base64!";

        var action = operation == "Approve"
            ? await model.OnPostApproveAsync(42)
            : await model.OnPostReleaseAsync(42);

        Assert.IsType<PageResult>(action);
        Assert.NotNull(model.Error);
        Assert.NotNull(model.Reservation);
        Assert.Equal(ReservationStatus.Proposed, model.Status);
        Assert.Equal(ReservationEquipment.Laser, model.Equipment);
        Assert.Equal(0, service.ApproveCalls + service.ReleaseCalls);
        Assert.False(model.TempData.ContainsKey("HoldMessage"));
    }

    [Theory]
    [InlineData("Approve")]
    [InlineData("Release")]
    public async Task Approval_handlers_describe_a_lost_update_as_a_changed_material_hold(string operation)
    {
        await using var db = CreateDb();
        await AddReservationAsync(db, 42);
        var service = new RecordingReservationService { Failure = new DbUpdateException("simulated lost update") };
        var model = NewDetailsModel(db, service);
        model.CorrelationId = Guid.NewGuid();
        model.ExpectedRowVersionBase64 = Convert.ToBase64String([1, 2, 3]);

        var action = operation == "Approve"
            ? await model.OnPostApproveAsync(42)
            : await model.OnPostReleaseAsync(42);

        Assert.IsType<PageResult>(action);
        Assert.Equal("This material hold was changed by someone else — refresh and try again.", model.Error);
        Assert.False(model.TempData.ContainsKey("HoldMessage"));
        Assert.DoesNotContain("This reservation was changed", ReadReservationPage("Details.cshtml.cs"));
    }

    private static DetailsModel NewDetailsModel(MaterialLedgerDbContext db, IReservationService service)
    {
        var pageContext = NewPageContext();
        return new(db, service)
        {
            PageContext = pageContext,
            TempData = new TempDataDictionary(pageContext.HttpContext, new DictionaryTempDataProvider())
        };
    }

    private static PageContext NewPageContext(string role = "Manager")
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "7"), new Claim(ClaimTypes.Role, role)], "test"))
        };
        return new PageContext { HttpContext = context };
    }

    private sealed class DictionaryTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static MaterialLedgerDbContext CreateDb() => new(new DbContextOptionsBuilder<MaterialLedgerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task AddReservationAsync(MaterialLedgerDbContext db, long id, ReservationStatus status = ReservationStatus.Proposed)
    {
        var user = new AppUser { AppUserId = 7, Username = "manager", DisplayName = "Manager", PasswordHash = "hash" };
        var spec = new MaterialSpec { MaterialSpecId = 1, MaterialFamily = "Steel", DisplayName = "Steel", ThicknessIn = .25m, IsActive = true };
        var location = new InventoryLocation { InventoryLocationId = 1, LocationCode = "S-1", DisplayName = "Shelf 1", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        var item = new InventoryItem { InventoryItemId = 1, PublicItemCode = "SHEET-1", MaterialSpec = spec, InventoryLocation = location, ItemKind = InventoryItemKind.FullSheet, Status = InventoryItemStatus.Available, QuantityOnHand = 1, ShapeClassification = ShapeClassification.Rectangular, LastObservedAtUtc = DateTime.UtcNow, LastObservedByUser = user };
        db.MaterialReservations.Add(new MaterialReservation { MaterialReservationId = id, InventoryItem = item, Status = status, Equipment = ReservationEquipment.Laser, CreatedAtUtc = DateTime.UtcNow, CreatedByUser = user, RowVersion = [1, 2, 3] });
        await db.SaveChangesAsync();
    }

    private sealed class RecordingReservationService : IReservationService
    {
        public int ApproveCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public Exception? Failure { get; init; }

        public Task<IdempotentResult<ReservationResult>> CreateReservationAsync(Guid correlationId, CreateReservationRequest request, int createdBy) => throw new NotImplementedException();
        public Task<ReservationResult> ApproveReservationAsync(Guid correlationId, long materialReservationId, byte[] expectedRowVersion, int approvedBy)
        {
            if (Failure is not null) throw Failure;
            ApproveCalls++;
            return Task.FromResult(new ReservationResult { MaterialReservationId = materialReservationId, Status = ReservationStatus.Approved });
        }
        public Task<IReadOnlyList<ReservationResult>> ApproveReservationBatchAsync(Guid correlationId, IReadOnlyList<ApproveReservationRequest> approvals, int approvedBy) => throw new NotImplementedException();
        public Task<ReservationResult> ReleaseReservationAsync(Guid correlationId, long materialReservationId, byte[] expectedRowVersion, int releasedBy, string? notes)
        {
            if (Failure is not null) throw Failure;
            ReleaseCalls++;
            return Task.FromResult(new ReservationResult { MaterialReservationId = materialReservationId, Status = ReservationStatus.Released });
        }
    }

    private static string ReadReservationPage(string fileName) => File.ReadAllText(
        Path.Combine(RepositoryRoot, "MaterialLedger.Web", "Pages", "Reservations", fileName));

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
