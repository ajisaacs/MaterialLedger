using System.Net;
using System.Security.Claims;
using System.Text;
using MaterialLedger.Data;
using MaterialLedger.Data.Census;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Materials;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using MaterialLedger.Web.Pages.Nests;
using MaterialLedger.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MaterialLedger.Tests;

public sealed class NestPresentationTests
{
    private static readonly Guid NestId = Guid.Parse("3f2b6c1e-8d4a-4f6b-9a2e-1c5d7e9f0a1b");

    [Fact]
    public void Nest_browser_exposes_status_and_search_filters_and_an_id_details_route()
    {
        var page = ReadPage("Nests", "Index.cshtml");

        Assert.Contains("View nests", page);
        Assert.Contains("<select asp-for=\"Status\">", page);
        Assert.Contains("asp-for=\"Search\"", page);
        Assert.Contains("All statuses", page);
        Assert.Contains("@foreach (var status in IndexModel.StatusOptions)", page);
        Assert.Contains("asp-page=\"Details\"", page);
        Assert.Contains("asp-route-id=\"@nest.Id\"", page);
        Assert.DoesNotContain("asp-for=\"Year\"", page);
        Assert.DoesNotContain("asp-for=\"Customer\"", page);
        Assert.DoesNotContain("asp-route-year", page);
    }

    [Fact]
    public void Nest_browser_shows_material_grade_and_thickness()
    {
        var page = ReadPage("Nests", "Index.cshtml");

        Assert.Contains("IndexModel.MaterialText(nest)", page);
        Assert.Equal("Steel A36 0.25\"", IndexModel.MaterialText(new OpenNestRecord { Material = "Steel", MaterialGrade = "A36", Thickness = 0.25m }));
        Assert.Equal("Aluminum 0.125\"", IndexModel.MaterialText(new OpenNestRecord { Material = "Aluminum", Thickness = 0.125m }));
        // A millimeter nest's header thickness is millimeters; the list shows inches.
        Assert.Equal("Steel HR 0.375\"", IndexModel.MaterialText(new OpenNestRecord { Material = "Steel", MaterialGrade = "HR", Thickness = 9.525m, Units = "millimeters" }));
    }

    [Fact]
    public void Nest_browser_status_options_use_the_OpenNest_wire_values()
    {
        Assert.Equal(["draft", "quote", "toBeCut", "hasBeenCut"], IndexModel.StatusOptions.Select(x => x.Value));
        Assert.Equal(["Draft", "Quote", "To Be Cut", "Has Been Cut"], IndexModel.StatusOptions.Select(x => x.Label));
        Assert.Equal("To Be Cut", IndexModel.StatusLabel("toBeCut"));
        Assert.Equal("onHold", IndexModel.StatusLabel("onHold"));
    }

    [Fact]
    public async Task Nest_browser_defaults_to_to_be_cut_newest_first_limited_to_100()
    {
        var handler = new RoutingHandler().Add("api/nests/query", HttpStatusCode.OK, $$"""{"items":[{{NestJson("toBeCut")}}],"total":1,"offset":0,"limit":100}""");
        var model = NewIndexModel(CreateClient(handler));

        await model.OnGetAsync();

        Assert.Equal("toBeCut", model.Status);
        Assert.Equal("/api/nests/query?status=toBeCut&sort=dateCreated&order=desc&offset=0&limit=100", handler.Requests.Single());
        Assert.Equal("N-1001", Assert.Single(model.Nests).Name);
        Assert.Null(model.Error);
    }

    [Fact]
    public async Task Nest_browser_all_statuses_sends_only_the_search()
    {
        var handler = new RoutingHandler().Add("api/nests/query", HttpStatusCode.OK, """{"items":[],"total":0,"offset":0,"limit":100}""");
        var model = NewIndexModel(CreateClient(handler));
        model.Status = null;
        model.Search = "acme";

        await model.OnGetAsync();

        Assert.Equal("/api/nests/query?search=acme&sort=dateCreated&order=desc&offset=0&limit=100", handler.Requests.Single());
    }

    [Fact]
    public async Task Nest_browser_reports_when_OpenNest_cannot_be_reached()
    {
        var model = NewIndexModel(CreateClient(new RoutingHandler().Add("api/nests/query", HttpStatusCode.InternalServerError, "")));

        await model.OnGetAsync();

        Assert.Equal("OpenNest nests could not be reached.", model.Error);
        Assert.Empty(model.Nests);
    }

    [Fact]
    public void Nest_details_shows_material_mapping_in_the_material_card_and_can_reserve_the_complete_program_sheet_set()
    {
        var page = ReadPage("Nests", "Details.cshtml");
        var model = File.ReadAllText(Path.Combine(RepositoryRoot, "MaterialLedger.Web", "Pages", "Nests", "Details.cshtml.cs"));

        Assert.StartsWith("@page \"{id:guid}\"", page);
        Assert.Contains("OpenNest material", page);
        Assert.Contains("nest-mapping-summary", page);
        Assert.Contains("nest-material-mapping-dialog", page);
        Assert.Contains("Map catalog material", page);
        Assert.Contains("Change mapping", page);
        Assert.Contains("showModal()", page);
        Assert.Contains("Catalog material", page);
        Assert.Contains("Thickness", page);
        Assert.Contains("nest-material-group", page);
        Assert.Contains("nest-material-thickness", page);
        Assert.Contains("data-material-group", page);
        Assert.Contains("updateThicknesses", page);
        Assert.Contains("Program sheet size", page);
        Assert.Contains("ProgramSheetRequirements", page);
        Assert.Contains("asp-page-handler=\"ReserveProgramSheets\"", page);
        Assert.Contains("Reserve all program sheets", page);
        Assert.Contains("creates all required holds together or creates none", page);
        Assert.Contains("nest-requirements-action", page);
        Assert.Contains("CreateReservationBatchAsync", model);
        Assert.Contains("No holds were created", model);
        Assert.Contains("BuildReservationPlan", model);
        Assert.Contains("OnPostRecordFoundSheetAsync", model);
        Assert.Contains("RecordOpeningBalanceAsync", model);
        Assert.Contains("ProgramSheetShortfall", model);
        Assert.Contains("Found while preparing nest {Nest.Name}", model);
        Assert.Contains("OpenNestNestId == id", model);
        Assert.Contains("nest-found-sheet-dialog", page);
        Assert.Contains("Record found sheet and retry reservation", page);
        Assert.Contains("Continue inventory search", page);
        Assert.Contains("FoundSheetLocationId", page);
        Assert.Contains("ShowFoundSheetDialog", page);
        Assert.Contains("Program material holds", page);
        Assert.Contains("ProgramReservations", page);
        // Each hold's link is chosen by HoldAction, so the target pages live in the model.
        Assert.Contains("\"/Reservations/Details\"", model);
        Assert.Contains("Material holds are already placed for this program", page);
        Assert.True(page.IndexOf("nest-mapping-summary", StringComparison.Ordinal) < page.IndexOf("nest-requirements-card", StringComparison.Ordinal));
        Assert.DoesNotContain("PEP", page);
    }

    [Fact]
    public void Nest_details_uses_a_dedicated_nest_workspace_layout()
    {
        var page = ReadPage("Nests", "Details.cshtml");
        var css = File.ReadAllText(Path.Combine(RepositoryRoot, "MaterialLedger.Web", "wwwroot", "css", "nests.css"));
        var appCss = File.ReadAllText(Path.Combine(RepositoryRoot, "MaterialLedger.Web", "wwwroot", "css", "app.css"));

        Assert.Contains("nest-workspace", page);
        Assert.Contains("nest-overview", page);
        Assert.Contains("nest-parts-panel", page);
        Assert.Contains("nest-material-card", page);
        Assert.Contains(".nest-mapping-summary", css);
        Assert.Contains(".nest-material-mapping-dialog", css);
        Assert.Contains("grid-template-columns: repeat(2, minmax(0, 1fr));", css);
        Assert.Contains(".nest-workspace", css);
        Assert.Contains(".nest-overview", css);
        Assert.Contains("@import url(\"nests.css\");", appCss);
    }

    [Fact]
    public void Nest_details_parts_table_shows_required_and_nested_counts()
    {
        var page = ReadPage("Nests", "Details.cshtml");

        Assert.Contains("<th>Part</th><th>Required</th><th>Nested</th>", page);
        Assert.Contains("@part.Required", page);
        Assert.Contains("@part.Nested", page);
        Assert.DoesNotContain("Part size", page);
    }

    [Fact]
    public void Nest_details_shows_a_warning_when_the_program_has_been_cut()
    {
        var page = ReadPage("Nests", "Details.cshtml");

        Assert.Contains("warning-banner", page);
        Assert.Contains("Model.AlreadyCut", page);
        Assert.Contains("already been cut", page);
    }

    [Fact]
    public void Nest_details_explains_and_blocks_holds_when_sheet_sizes_are_unavailable()
    {
        var page = ReadPage("Nests", "Details.cshtml");

        Assert.Contains("@if (Model.SheetsUnavailable)", page);
        Assert.Contains("OpenNest did not return sheet sizes for this nest", page);
        Assert.Contains("Model.SheetsUnavailable || Model.AcceptedSpecs.Count == 0 || Model.ProgramSheetRequirements.Count == 0 ? \"disabled\" : null", page);
    }

    [Fact]
    public async Task Nest_details_returns_not_found_when_OpenNest_has_no_such_nest()
    {
        await using var db = CreateDb();
        var handler = new RoutingHandler().Add($"api/nests/{NestId}", HttpStatusCode.NotFound, "");

        var result = await NewDetailsModel(db, handler).OnGetAsync(NestId);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Nest_details_shows_the_nest_without_sheets_when_the_sheets_endpoint_is_missing()
    {
        await using var db = CreateDb();
        var handler = new RoutingHandler()
            .Add($"api/nests/{NestId}/sheets", HttpStatusCode.NotFound, "")
            .Add($"api/nests/{NestId}", HttpStatusCode.OK, NestJson("hasBeenCut"));
        var model = NewDetailsModel(db, handler);

        var result = await model.OnGetAsync(NestId);

        Assert.IsType<PageResult>(result);
        Assert.Equal("N-1001", model.Nest!.Name);
        Assert.True(model.SheetsUnavailable);
        Assert.Empty(model.ProgramSheetRequirements);
        Assert.Empty(model.Parts);
        Assert.Null(model.Error);
        Assert.True(model.AlreadyCut);
    }

    [Fact]
    public async Task Nest_details_reserve_is_refused_without_sheet_sizes()
    {
        await using var db = CreateDb();
        await SeedMappingAsync(db);
        var handler = new RoutingHandler()
            .Add($"api/nests/{NestId}/sheets", HttpStatusCode.NotFound, "")
            .Add($"api/nests/{NestId}", HttpStatusCode.OK, NestJson("toBeCut"));
        var model = NewDetailsModel(db, handler);

        var result = await model.OnPostReserveProgramSheetsAsync(NestId);

        Assert.IsType<PageResult>(result);
        Assert.Equal("OpenNest did not return sheet sizes for this nest, so no holds can be created yet.", model.Error);
    }

    [Fact]
    public async Task Nest_details_finds_the_approved_OpenNest_mapping_by_material_grade_and_thickness_key()
    {
        await using var db = CreateDb();
        await SeedMappingAsync(db);
        var handler = new RoutingHandler()
            .Add($"api/nests/{NestId}/sheets", HttpStatusCode.OK, $$"""
                {"nestId":"{{NestId}}","revision":3,
                 "sheets":[{"width":60,"length":120,"quantity":1},{"width":48,"length":96,"quantity":2}],
                 "parts":[{"name":"BRACKET","required":10,"nested":8}]}
                """)
            .Add($"api/nests/{NestId}", HttpStatusCode.OK, NestJson("toBeCut", material: " steel ", grade: "a36"));
        var model = NewDetailsModel(db, handler);

        await model.OnGetAsync(NestId);

        Assert.Equal(11, model.Mapping?.MaterialSpecId);
        Assert.Equal(11, model.MaterialSpecId);
        Assert.False(model.SheetsUnavailable);
        Assert.False(model.AlreadyCut);
        Assert.Equal(
            [new ProgramSheetRequirement(48, 96, 2), new ProgramSheetRequirement(60, 120, 1)],
            model.ProgramSheetRequirements);
        var part = Assert.Single(model.Parts);
        Assert.Equal(("BRACKET", 10, 8), (part.Name, part.Required, part.Nested));
    }

    [Fact]
    public async Task Nest_details_lists_only_active_holds_for_this_OpenNest_nest()
    {
        await using var db = CreateDb();
        var user = new AppUser { AppUserId = 7, Username = "manager", DisplayName = "Manager", PasswordHash = "hash" };
        var spec = new MaterialSpec { MaterialSpecId = 1, MaterialFamily = "Steel", DisplayName = "Steel", ThicknessIn = .25m, IsActive = true };
        var location = new InventoryLocation { InventoryLocationId = 1, LocationCode = "S-1", DisplayName = "Shelf 1", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        var item = new InventoryItem { InventoryItemId = 1, PublicItemCode = "SHEET-1", MaterialSpec = spec, InventoryLocation = location, ItemKind = InventoryItemKind.FullSheet, Status = InventoryItemStatus.Available, QuantityOnHand = 1, ShapeClassification = ShapeClassification.Rectangular, LastObservedAtUtc = DateTime.UtcNow, LastObservedByUser = user };
        MaterialReservation Hold(long id, Guid? nestId, ReservationStatus status) => new()
        {
            MaterialReservationId = id, InventoryItem = item, OpenNestNestId = nestId, NestName = "N-1001", Status = status,
            Equipment = ReservationEquipment.Laser, CreatedAtUtc = DateTime.UtcNow, CreatedByUser = user, RowVersion = [1],
        };
        db.MaterialReservations.AddRange(
            Hold(1, NestId, ReservationStatus.Proposed),
            Hold(2, NestId, ReservationStatus.Released),
            Hold(3, Guid.NewGuid(), ReservationStatus.Proposed),
            Hold(4, null, ReservationStatus.Approved));
        await db.SaveChangesAsync();
        var handler = new RoutingHandler()
            .Add($"api/nests/{NestId}/sheets", HttpStatusCode.NotFound, "")
            .Add($"api/nests/{NestId}", HttpStatusCode.OK, NestJson("toBeCut"));
        var model = NewDetailsModel(db, handler);

        await model.OnGetAsync(NestId);

        var hold = Assert.Single(model.ProgramReservations);
        Assert.Equal(1, hold.MaterialReservationId);
        // The holds panel shows the item's material and location, so both must be loaded with the hold.
        Assert.Equal("Steel", hold.InventoryItem?.MaterialSpec?.DisplayName);
        Assert.Equal("S-1", hold.InventoryItem?.InventoryLocation?.LocationCode);
        Assert.False(model.ShowHoldPlan);
    }

    [Fact]
    public async Task Nest_details_plans_holds_from_the_acceptance_rule_with_coded_items_and_substitutes()
    {
        await using var db = CreateDb();
        await SeedRuleStockAsync(db);
        var handler = new RoutingHandler()
            .Add($"api/nests/{NestId}/sheets", HttpStatusCode.OK, $$$"""
                {"nestId":"{{{NestId}}}","revision":3,"units":"inches",
                 "sheets":[{"width":30,"length":52.5,"quantity":2},{"width":48,"length":96,"quantity":1}],
                 "parts":[],
                 "plates":[
                   {"index":0,"width":30,"length":52.5,"quantity":2,"stockItemCodes":["DROP-1182"],
                    "expectedRemnant":{"width":10,"length":30,"source":"cutoff"}},
                   {"index":1,"width":48,"length":96,"quantity":1,"stockItemCodes":[],"expectedRemnant":null}]}
                """)
            .Add($"api/nests/{NestId}", HttpStatusCode.OK, NestJson("toBeCut", grade: "HR"));
        var model = NewDetailsModel(db, handler);

        await model.OnGetAsync(NestId);

        Assert.True(model.HasAcceptanceRule);
        Assert.Null(model.Mapping);
        Assert.Equal([(21L, 1, (string?)null), (22L, 2, "A1011 P&O for HR")],
            model.AcceptedSpecs.Select(spec => (spec.MaterialSpecId, spec.Rank, spec.SubstituteLabel)));
        Assert.Equal(["DROP-1182", "DROP-2", "PO-SHEET"], model.AvailableItems.Select(item => item.PublicItemCode));
        Assert.Empty(model.Plan.Shortfalls);
        Assert.Empty(model.Plan.Notices);
        Assert.True(model.ShowHoldPlan);
        Assert.Collection(model.Plan.Holds,
            hold => { Assert.Equal(("DROP-1182", true, (string?)null), (hold.ItemCode, hold.HeldByCode, hold.SubstituteLabel)); Assert.Equal(10m, hold.Sheet.ExpectedRemnant!.Width); },
            hold => { Assert.Equal(("DROP-2", false, (string?)"A1011 P&O for HR"), (hold.ItemCode, hold.HeldByCode, hold.SubstituteLabel)); Assert.Equal(30m, hold.Sheet.ExpectedRemnant!.Length); },
            hold => { Assert.Equal(("PO-SHEET", false, (string?)"A1011 P&O for HR"), (hold.ItemCode, hold.HeldByCode, hold.SubstituteLabel)); Assert.Null(hold.Sheet.ExpectedRemnant); });
    }

    [Fact]
    public async Task Nest_details_converts_a_millimeter_nest_before_matching_inventory()
    {
        await using var db = CreateDb();
        await SeedRuleStockAsync(db);
        var handler = new RoutingHandler()
            .Add($"api/nests/{NestId}/sheets", HttpStatusCode.OK, $$"""
                {"nestId":"{{NestId}}","revision":3,"units":"millimeters",
                 "sheets":[{"width":1219.2,"length":2438.4,"quantity":1}],"parts":[]}
                """)
            // A millimeter nest's header thickness is millimeters too: 6.35 mm is 1/4".
            .Add($"api/nests/{NestId}", HttpStatusCode.OK, NestJson("toBeCut", grade: "HR", thickness: 6.35));
        var model = NewDetailsModel(db, handler);

        await model.OnGetAsync(NestId);

        Assert.Equal("millimeters", model.SheetUnits);
        Assert.Equal(0.25m, model.ThicknessIn);
        Assert.Equal([new ProgramSheetRequirement(48, 96, 1)], model.ProgramSheetRequirements);
        Assert.Equal("PO-SHEET", Assert.Single(model.Plan.Holds).ItemCode);
    }

    [Fact]
    public async Task Nest_details_without_a_mapping_or_rule_still_offers_the_map_flow_and_blocks_holds()
    {
        await using var db = CreateDb();
        var handler = new RoutingHandler()
            .Add($"api/nests/{NestId}/sheets", HttpStatusCode.OK, $$"""
                {"nestId":"{{NestId}}","revision":3,"sheets":[{"width":48,"length":96,"quantity":1}],"parts":[]}
                """)
            .Add($"api/nests/{NestId}", HttpStatusCode.OK, NestJson("toBeCut"));
        var model = NewDetailsModel(db, handler);

        var result = await model.OnPostReserveProgramSheetsAsync(NestId);

        Assert.IsType<PageResult>(result);
        Assert.False(model.HasAcceptanceRule);
        Assert.Empty(model.AcceptedSpecs);
        Assert.StartsWith("Map the OpenNest material or give it an acceptance rule", model.Error);
        Assert.False(model.ShowHoldPlan);
        Assert.Contains("Map catalog material", ReadPage("Nests", "Details.cshtml"));
    }

    [Fact]
    public void Nest_browser_copy_describes_holding_approving_and_recording_cut_results()
    {
        var page = ReadPage("Nests", "Index.cshtml");

        Assert.Contains("Open a nest to hold its sheets, approve the material holds and record the cut results.", page);
        Assert.DoesNotContain("only after you select a mapped on-hand item", page);
        Assert.DoesNotContain("close out", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("closeout", StripPagePaths(page), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reservation", page, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Nest_details_holds_panel_is_the_first_panel_and_lists_each_hold_with_one_action()
    {
        var page = ReadPage("Nests", "Details.cshtml");
        var model = File.ReadAllText(Path.Combine(RepositoryRoot, "MaterialLedger.Web", "Pages", "Nests", "Details.cshtml.cs"));
        var panel = Between(page, "nest-holds-panel", "@if (Model.ShowHoldPlan)");

        // Ahead of the parts/material overview, not a link list in the sidebar.
        Assert.True(page.IndexOf("nest-holds-panel", StringComparison.Ordinal) < page.IndexOf("class=\"nest-overview\"", StringComparison.Ordinal));
        Assert.DoesNotContain("nest-reservations-list", page);
        Assert.DoesNotContain("nest-reservations-card", page);
        Assert.Contains("@if (Model.ProgramReservations.Count > 0)", page);

        // A desktop table and a mobile-card copy, kept in step: item, material, location, workflow label, one action.
        Assert.Contains("<table class=\"desktop-table nest-holds-table\">", panel);
        Assert.Contains("<div class=\"mobile-card-grid mobile-card nest-holds-cards\">", panel);
        Assert.Equal(2, Count(panel, "@foreach (var hold in Model.ProgramReservations)"));
        Assert.Equal(2, Count(panel, "@hold.InventoryItem?.PublicItemCode"));
        Assert.Equal(2, Count(panel, "@hold.InventoryItem?.MaterialSpec?.DisplayName"));
        Assert.Equal(2, Count(panel, "@hold.InventoryItem?.InventoryLocation?.LocationCode"));
        Assert.Equal(2, Count(panel, "var workflow = ReservationWorkflowDisplay.For(hold.Status);"));
        Assert.Equal(2, Count(panel, "<span class=\"workflow-status @workflow.CssClass\">@workflow.Label</span>"));
        Assert.Equal(2, Count(panel, "var action = Model.HoldActionFor(hold);"));
        Assert.Equal(2, Count(panel, "asp-page=\"@action.Page\" asp-route-id=\"@hold.MaterialReservationId\">@action.Label</a>"));

        // The friendly workflow label only; the raw status enum is never printed.
        Assert.DoesNotContain("@hold.Status", page);
        Assert.DoesNotContain("@reservation.Status", page);
        Assert.Contains(".ThenInclude(item => item!.MaterialSpec)", model);
        Assert.Contains(".ThenInclude(item => item!.InventoryLocation)", model);
    }

    [Theory]
    [InlineData(ReservationStatus.Proposed, true, false, "Review approval", "/Reservations/Details", true)]
    [InlineData(ReservationStatus.Proposed, true, true, "Review approval", "/Reservations/Details", true)]
    [InlineData(ReservationStatus.Proposed, false, true, "View hold", "/Reservations/Details", false)]
    [InlineData(ReservationStatus.Approved, false, true, "Record cut result", "/Closeout/Details", true)]
    [InlineData(ReservationStatus.Approved, true, true, "Record cut result", "/Closeout/Details", true)]
    [InlineData(ReservationStatus.AwaitingCloseout, false, true, "Record cut result", "/Closeout/Details", true)]
    [InlineData(ReservationStatus.Approved, true, false, "View hold", "/Reservations/Details", false)]
    [InlineData(ReservationStatus.AwaitingCloseout, true, false, "View hold", "/Reservations/Details", false)]
    [InlineData(ReservationStatus.Released, true, true, "View hold", "/Reservations/Details", false)]
    public void Nest_hold_action_follows_the_hold_status_and_the_users_role(
        ReservationStatus status, bool canApprove, bool canRecordCutResult, string label, string page, bool isTask)
    {
        Assert.Equal(new NestHoldAction(label, page, isTask), DetailsModel.HoldAction(status, canApprove, canRecordCutResult));
    }

    [Fact]
    public void Nest_details_approve_all_form_is_rendered_once_and_posts_each_proposed_hold_with_its_row_version()
    {
        var page = ReadPage("Nests", "Details.cshtml");
        var panel = Between(page, "nest-holds-panel", "@if (Model.ShowHoldPlan)");
        var form = Between(panel, "<form method=\"post\" asp-page-handler=\"ApproveAllHolds\"", "</form>");

        Assert.Equal(1, Count(page, "asp-page-handler=\"ApproveAllHolds\""));
        Assert.Contains("@if (Model.ShowApproveAllHolds)", panel);
        Assert.Contains("@Html.AntiForgeryToken()", form);
        Assert.Contains("<input type=\"hidden\" name=\"CorrelationId\" value=\"@Guid.NewGuid()\" />", form);
        Assert.Contains("var proposedHolds = Model.ProposedHolds;", page);
        Assert.Contains("name=\"HoldApprovals[@(index)].MaterialReservationId\" value=\"@proposedHolds[index].MaterialReservationId\"", form);
        Assert.Contains("name=\"HoldApprovals[@(index)].RowVersionBase64\" value=\"@Convert.ToBase64String(proposedHolds[index].RowVersion)\"", form);
        Assert.Contains("<button type=\"submit\" class=\"button button-primary\" autocomplete=\"off\">Approve all holds</button>", form);
        // A second click cannot post the form twice; with no script it still posts normally.
        Assert.StartsWith("<form method=\"post\" asp-page-handler=\"ApproveAllHolds\" onsubmit=\"this.querySelector('button[type=submit]').disabled = true\">", form);
        Assert.DoesNotContain("disabled>", form);
        Assert.DoesNotContain(" disabled ", form);

        // One form above both list copies: the desktop table and the mobile cards carry no inputs.
        Assert.True(panel.IndexOf("</form>", StringComparison.Ordinal) < panel.IndexOf("desktop-table", StringComparison.Ordinal));
        Assert.Equal(1, Count(panel, "<form"));
        Assert.Equal(1, Count(page, "HoldApprovals[@(index)].MaterialReservationId"));
        Assert.DoesNotContain("<input", panel[panel.IndexOf("desktop-table", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void Nest_details_links_operators_and_managers_to_the_nest_cut_result_form()
    {
        var page = ReadPage("Nests", "Details.cshtml");
        var panel = Between(page, "nest-holds-panel", "@if (Model.ShowHoldPlan)");

        Assert.Contains("@if (Model.ShowRecordCutResults)", panel);
        Assert.Contains("<a class=\"button button-primary\" asp-page=\"/Closeout/Nest\" asp-route-nestId=\"@Model.Nest.Id\">Record cut results</a>", panel);
        Assert.Equal(1, Count(page, "asp-page=\"/Closeout/Nest\""));
    }

    [Fact]
    public void Nest_details_user_facing_copy_says_material_hold_and_cut_result()
    {
        var page = ReadPage("Nests", "Details.cshtml");
        // The holds panel and the hold plan: everything between the banners and the overview.
        var panels = Between(page, "nest-holds-panel", "class=\"nest-overview\"");

        Assert.Contains("material hold", panels, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cut result", panels);
        // As words a user reads; identifiers such as ProgramReservations do not count.
        Assert.DoesNotMatch(@"\b[Rr]eservations?\b", panels);
        Assert.DoesNotMatch(@"(?i)\bclose\s?outs?\b", StripPagePaths(panels));
    }

    [Fact]
    public void Nest_details_shows_the_confirmation_message_under_the_nest_header()
    {
        var page = ReadPage("Nests", "Details.cshtml");
        var model = File.ReadAllText(Path.Combine(RepositoryRoot, "MaterialLedger.Web", "Pages", "Nests", "Details.cshtml.cs"));

        Assert.Contains("@if (TempData[\"Message\"] is string message)", page);
        Assert.Contains("<p class=\"alert-success\" role=\"status\">@message</p>", page);
        Assert.True(page.IndexOf("</header>", StringComparison.Ordinal) < page.IndexOf("TempData[\"Message\"]", StringComparison.Ordinal));
        Assert.True(page.IndexOf("TempData[\"Message\"]", StringComparison.Ordinal) < page.IndexOf("nest-holds-panel", StringComparison.Ordinal));
        // Both the reserve and the approve-all handlers confirm through it.
        Assert.Equal(2, Count(model, "TempData[\"Message\"] = "));
    }

    [Fact]
    public void Nest_details_shows_the_hold_plan_before_the_reserve_button()
    {
        var page = ReadPage("Nests", "Details.cshtml");
        var plan = Between(page, "@if (Model.ShowHoldPlan)", "class=\"nest-overview\"");
        var requirements = Between(page, "class=\"nest-requirements-card\"", "</aside>");
        const string reserveForm = "@{ await ReserveProgramSheetsFormAsync(); }";

        // One form, so the button's availability is written once; it is placed in exactly two spots.
        Assert.Equal(1, Count(page, "asp-page-handler=\"ReserveProgramSheets\""));
        Assert.Equal(1, Count(page, "Reserve all program sheets</button>"));
        Assert.Equal(1, Count(page, "async Task ReserveProgramSheetsFormAsync()"));
        Assert.Equal(2, Count(page, reserveForm));

        // With a plan: the plan's notices, holds and shortfalls come first, the button closes the panel.
        Assert.Contains("aria-label=\"Hold plan\"", plan);
        Assert.True(plan.IndexOf("nest-plan-notices", StringComparison.Ordinal) < plan.IndexOf(reserveForm, StringComparison.Ordinal));
        Assert.True(plan.IndexOf("nest-plan-table", StringComparison.Ordinal) < plan.IndexOf(reserveForm, StringComparison.Ordinal));
        Assert.True(plan.IndexOf("nest-plan-short", StringComparison.Ordinal) < plan.IndexOf(reserveForm, StringComparison.Ordinal));
        Assert.True(plan.IndexOf("</table>", StringComparison.Ordinal) < plan.IndexOf(reserveForm, StringComparison.Ordinal));
        Assert.Contains("@if (User.IsInRole(\"Programmer\") || User.IsInRole(\"Manager\"))", plan);

        // Without a plan: the program-sheets card keeps the guidance and the same button, as before.
        Assert.Contains("@if (!Model.ShowHoldPlan && (User.IsInRole(\"Programmer\") || User.IsInRole(\"Manager\")))", requirements);
        Assert.Contains("nest-requirements-action", requirements);
        Assert.Contains("Map the OpenNest material, or give it an acceptance rule, before reserving the program sheets.", requirements);
        Assert.Contains(reserveForm, requirements);

        // The plan panel sits above the overview and the on-hand list, not under them.
        Assert.True(page.IndexOf("aria-label=\"Hold plan\"", StringComparison.Ordinal) < page.IndexOf("class=\"nest-overview\"", StringComparison.Ordinal));
        Assert.True(page.IndexOf("aria-label=\"Hold plan\"", StringComparison.Ordinal) < page.IndexOf("aria-label=\"Matching on-hand material\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Nest_details_reserve_form_asks_first_on_a_nest_that_was_already_held_or_cut()
    {
        var page = ReadPage("Nests", "Details.cshtml");
        var helper = Between(page, "async Task ReserveProgramSheetsFormAsync()", "@if (Model.Nest is null)");

        // The prompt comes from the model. When it is null no onsubmit is rendered (Razor drops a
        // null attribute), so a nest that was never held and is not cut posts exactly as before.
        Assert.Contains("<form method=\"post\" asp-page-handler=\"ReserveProgramSheets\" data-confirm=\"@Model.ReserveAgainPrompt\" onsubmit=\"@(Model.ReserveAgainPrompt is null ? null : \"return confirm(this.dataset.confirm)\")\">", helper);
        // The same warning as visible text beside the button, so it does not depend on script.
        Assert.Contains("if (Model.ReserveAgainNote is { } reserveAgainNote)", helper);
        Assert.Contains("<p class=\"nest-reserve-again\" role=\"note\">@reserveAgainNote</p>", helper);
        Assert.True(helper.IndexOf("nest-reserve-again", StringComparison.Ordinal) < helper.IndexOf("<form", StringComparison.Ordinal));
        // The button itself is neither removed nor disabled by the warning.
        Assert.Contains("Model.SheetsUnavailable || Model.AcceptedSpecs.Count == 0 || Model.ProgramSheetRequirements.Count == 0 ? \"disabled\" : null", helper);
        Assert.DoesNotContain("ReserveAgain", helper[helper.IndexOf("<button", StringComparison.Ordinal)..]);
        Assert.Equal(1, Count(page, "data-confirm="));
        Assert.Contains(".nest-reserve-again", File.ReadAllText(Path.Combine(RepositoryRoot, "MaterialLedger.Web", "wwwroot", "css", "nests.css")));
    }

    [Theory]
    [InlineData(0, 0, false, null)]
    [InlineData(1, 0, false, "This nest already has 1 material hold.")]
    [InlineData(4, 0, false, "This nest already has 4 material holds.")]
    [InlineData(4, 2, false, "This nest already has 4 material holds (2 with a cut result recorded).")]
    [InlineData(1, 1, false, "This nest already has 1 material hold (1 with a cut result recorded).")]
    [InlineData(0, 0, true, "OpenNest marks this nest Has Been Cut.")]
    [InlineData(3, 3, true, "This nest already has 3 material holds (3 with a cut result recorded), and OpenNest marks it Has Been Cut.")]
    [InlineData(2, 0, true, "This nest already has 2 material holds, and OpenNest marks it Has Been Cut.")]
    public void Nest_reserve_again_reason_names_the_existing_holds_and_the_cut_status(int holds, int withCutResult, bool alreadyCut, string? expected)
    {
        Assert.Equal(expected, DetailsModel.ReserveAgainReasonFor(holds, withCutResult, alreadyCut));
    }

    [Fact]
    public async Task Nest_details_reserve_does_not_ask_on_a_nest_that_was_never_held_and_is_not_cut()
    {
        await using var db = CreateDb();
        // Holds that were released or cancelled, another nest's holds and legacy holds do not count.
        await SeedNestHoldsAsync(db,
            (1, NestId, ReservationStatus.Released), (2, NestId, ReservationStatus.Cancelled),
            (3, Guid.NewGuid(), ReservationStatus.ClosedConsumed), (4, null, ReservationStatus.Approved));
        var model = NewDetailsModel(db, NestWithoutSheets());

        await model.OnGetAsync(NestId);

        Assert.Empty(model.ProgramReservations);
        Assert.Equal(0, model.CutResultHoldCount);
        Assert.Null(model.ReserveAgainReason);
        Assert.Null(model.ReserveAgainPrompt);
        Assert.Null(model.ReserveAgainNote);
    }

    [Fact]
    public async Task Nest_details_reserve_asks_first_while_the_nest_has_open_holds()
    {
        await using var db = CreateDb();
        await SeedNestHoldsAsync(db,
            (1, NestId, ReservationStatus.Proposed), (2, NestId, ReservationStatus.Approved), (3, NestId, ReservationStatus.AwaitingCloseout),
            (4, NestId, ReservationStatus.ClosedConsumed), (5, NestId, ReservationStatus.Released));
        var model = NewDetailsModel(db, NestWithoutSheets());

        await model.OnGetAsync(NestId);

        Assert.Equal(3, model.ProgramReservations.Count);
        Assert.Equal(1, model.CutResultHoldCount);
        Assert.Equal("This nest already has 4 material holds (1 with a cut result recorded). Hold sheets for it again?", model.ReserveAgainPrompt);
        Assert.Equal("This nest already has 4 material holds (1 with a cut result recorded). Reserving again holds another set of sheets.", model.ReserveAgainNote);
    }

    [Fact]
    public async Task Nest_details_reserve_asks_first_when_every_hold_is_closed_and_the_hold_plan_is_back()
    {
        await using var db = CreateDb();
        await SeedRuleStockAsync(db);
        // The nest was held and cut before: one sheet consumed, one returned, one left needing review.
        db.MaterialReservations.AddRange(new[] { ReservationStatus.ClosedConsumed, ReservationStatus.ClosedReturned, ReservationStatus.Exception }
            .Select((status, index) => new MaterialReservation
            {
                MaterialReservationId = 50 + index, InventoryItemId = 3, OpenNestNestId = NestId, NestName = "N-1001", Status = status,
                Equipment = ReservationEquipment.Laser, CreatedAtUtc = DateTime.UtcNow, CreatedBy = 7, RowVersion = [1],
            }));
        await db.SaveChangesAsync();
        var handler = new RoutingHandler()
            .Add($"api/nests/{NestId}/sheets", HttpStatusCode.OK, $$"""
                {"nestId":"{{NestId}}","revision":3,"units":"inches","sheets":[{"width":48,"length":96,"quantity":1}],"parts":[]}
                """)
            .Add($"api/nests/{NestId}", HttpStatusCode.OK, NestJson("toBeCut", grade: "HR"));
        var model = NewDetailsModel(db, handler);

        await model.OnGetAsync(NestId);

        // No open hold, so the plan and its "Reserve all program sheets" button are shown again...
        Assert.Empty(model.ProgramReservations);
        Assert.True(model.ShowHoldPlan);
        Assert.Equal("PO-SHEET", Assert.Single(model.Plan.Holds).ItemCode);
        // ...and the button asks before holding the sheets a second time.
        Assert.Equal(3, model.CutResultHoldCount);
        Assert.Equal("This nest already has 3 material holds (3 with a cut result recorded). Hold sheets for it again?", model.ReserveAgainPrompt);
        Assert.NotNull(model.ReserveAgainNote);
    }

    [Fact]
    public async Task Nest_details_reserve_asks_first_when_OpenNest_marks_the_nest_cut()
    {
        await using var db = CreateDb();
        var handler = new RoutingHandler()
            .Add($"api/nests/{NestId}/sheets", HttpStatusCode.NotFound, "")
            .Add($"api/nests/{NestId}", HttpStatusCode.OK, NestJson("hasBeenCut"));
        var model = NewDetailsModel(db, handler);

        await model.OnGetAsync(NestId);

        Assert.True(model.AlreadyCut);
        Assert.Equal("OpenNest marks this nest Has Been Cut. Hold sheets for it again?", model.ReserveAgainPrompt);
        Assert.Equal("OpenNest marks this nest Has Been Cut. Reserving again holds another set of sheets.", model.ReserveAgainNote);
    }

    [Fact]
    public void Nest_details_new_panels_are_styled_in_nests_css()
    {
        var css = File.ReadAllText(Path.Combine(RepositoryRoot, "MaterialLedger.Web", "wwwroot", "css", "nests.css"));

        Assert.Contains(".nest-holds-panel", css);
        Assert.Contains(".nest-holds-actions", css);
        Assert.Contains(".nest-holds-table", css);
        Assert.Contains(".nest-holds-cards", css);
        Assert.Contains(".nest-plan-action", css);
        Assert.DoesNotContain(".nest-reservations-", css);
    }

    [Theory]
    [InlineData("Manager", true, true)]
    [InlineData("Programmer", true, false)]
    [InlineData("Operator", false, true)]
    [InlineData("Viewer", false, false)]
    public async Task Nest_details_offers_the_batch_actions_by_role(string role, bool approveAll, bool recordCutResults)
    {
        await using var db = CreateDb();
        await SeedNestHoldsAsync(db, (1, NestId, ReservationStatus.Proposed), (2, NestId, ReservationStatus.Approved));
        var model = NewDetailsModel(db, NestWithoutSheets(), role);

        await model.OnGetAsync(NestId);

        Assert.Equal(approveAll, model.ShowApproveAllHolds);
        Assert.Equal(recordCutResults, model.ShowRecordCutResults);
        Assert.Equal([1L], model.ProposedHolds.Select(hold => hold.MaterialReservationId));
    }

    [Theory]
    [InlineData(ReservationStatus.Proposed, true, false)]
    [InlineData(ReservationStatus.Approved, false, true)]
    [InlineData(ReservationStatus.AwaitingCloseout, false, true)]
    public async Task Nest_details_offers_a_batch_action_only_when_a_hold_is_in_the_matching_step(
        ReservationStatus status, bool approveAll, bool recordCutResults)
    {
        await using var db = CreateDb();
        await SeedNestHoldsAsync(db, (1, NestId, status));
        var model = NewDetailsModel(db, NestWithoutSheets());

        await model.OnGetAsync(NestId);

        Assert.Equal(approveAll, model.ShowApproveAllHolds);
        Assert.Equal(recordCutResults, model.ShowRecordCutResults);
    }

    [Fact]
    public async Task Approve_all_holds_approves_every_posted_hold_of_the_nest_and_confirms()
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db,
            (1, NestId, ReservationStatus.Proposed), (2, NestId, ReservationStatus.Proposed), (3, Guid.NewGuid(), ReservationStatus.Proposed));
        var model = NewDetailsModel(db, NestWithoutSheets());
        model.CorrelationId = Guid.NewGuid();
        model.HoldApprovals = [Approval(holds[0]), Approval(holds[1])];

        var result = await model.OnPostApproveAllHoldsAsync(NestId);

        var redirect = Assert.IsType<RedirectToPageResult>(result);
        Assert.Null(redirect.PageName);
        Assert.Equal(NestId, redirect.RouteValues!["id"]);
        Assert.Equal("Approved 2 holds for nest N-1001 — ready for cutting.", model.TempData["Message"]);
        Assert.Null(model.Error);
        Assert.Equal(
            [ReservationStatus.Approved, ReservationStatus.Approved, ReservationStatus.Proposed],
            holds.Select(hold => hold.Status));
        Assert.All(holds.Take(2), hold =>
        {
            Assert.Equal(7, hold.ApprovedBy);
            Assert.NotNull(hold.ApprovedAtUtc);
            Assert.Equal(InventoryItemStatus.Reserved, hold.InventoryItem!.Status);
        });
        Assert.Equal(InventoryItemStatus.Available, holds[2].InventoryItem!.Status);
    }

    [Fact]
    public async Task Approve_all_holds_confirms_a_single_hold_in_the_singular()
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db, (1, NestId, ReservationStatus.Proposed));
        var model = NewDetailsModel(db, NestWithoutSheets(), "Programmer");
        model.CorrelationId = Guid.NewGuid();
        model.HoldApprovals = [Approval(holds[0])];

        Assert.IsType<RedirectToPageResult>(await model.OnPostApproveAllHoldsAsync(NestId));

        Assert.Equal("Approved 1 hold for nest N-1001 — ready for cutting.", model.TempData["Message"]);
    }

    [Fact]
    public async Task Approve_all_holds_rejects_a_posted_hold_from_another_nest_and_approves_nothing()
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db,
            (1, NestId, ReservationStatus.Proposed), (2, Guid.NewGuid(), ReservationStatus.Proposed), (3, null, ReservationStatus.Proposed));
        var model = NewDetailsModel(db, NestWithoutSheets());
        model.CorrelationId = Guid.NewGuid();
        model.HoldApprovals = [Approval(holds[0]), Approval(holds[1])];

        var result = await model.OnPostApproveAllHoldsAsync(NestId);

        Assert.IsType<PageResult>(result);
        Assert.StartsWith("No holds were approved:", model.Error);
        Assert.Contains("not an open hold of this nest", model.Error);
        AssertNothingApproved(db, model, holds);
        // The page re-renders with the nest and its own hold still waiting for approval.
        Assert.Equal("N-1001", model.Nest!.Name);
        Assert.Equal([1L], model.ProposedHolds.Select(hold => hold.MaterialReservationId));
    }

    [Theory]
    [InlineData(ReservationStatus.Released)]
    [InlineData(ReservationStatus.ClosedConsumed)]
    public async Task Approve_all_holds_rejects_a_posted_hold_of_this_nest_that_is_no_longer_open(ReservationStatus status)
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db, (1, NestId, ReservationStatus.Proposed), (2, NestId, status));
        var model = NewDetailsModel(db, NestWithoutSheets());
        model.CorrelationId = Guid.NewGuid();
        model.HoldApprovals = [Approval(holds[0]), Approval(holds[1])];

        var result = await model.OnPostApproveAllHoldsAsync(NestId);

        Assert.IsType<PageResult>(result);
        Assert.StartsWith("No holds were approved:", model.Error);
        Assert.Equal([ReservationStatus.Proposed, status], holds.Select(hold => hold.Status));
        Assert.False(model.TempData.ContainsKey("Message"));
        Assert.Empty(db.OperationLogs);
    }

    [Fact]
    public async Task Approve_all_holds_rejects_an_empty_submission()
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db, (1, NestId, ReservationStatus.Proposed));
        var model = NewDetailsModel(db, NestWithoutSheets());
        model.CorrelationId = Guid.NewGuid();

        var result = await model.OnPostApproveAllHoldsAsync(NestId);

        Assert.IsType<PageResult>(result);
        Assert.StartsWith("No holds were approved:", model.Error);
        AssertNothingApproved(db, model, holds);
    }

    [Fact]
    public async Task Approve_all_holds_shows_the_service_refusal_as_the_error_and_approves_nothing()
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db, (1, NestId, ReservationStatus.Proposed), (2, NestId, ReservationStatus.Proposed));
        var model = NewDetailsModel(db, NestWithoutSheets());
        model.CorrelationId = Guid.NewGuid();
        // The second hold was changed by someone else after the page was rendered.
        model.HoldApprovals = [Approval(holds[0]), new NestHoldApprovalInput { MaterialReservationId = 2, RowVersionBase64 = Convert.ToBase64String(new byte[] { 9, 9 }) }];

        var result = await model.OnPostApproveAllHoldsAsync(NestId);

        Assert.IsType<PageResult>(result);
        Assert.Equal("No holds were approved: Reservation 2 was changed by someone else since it was loaded. Refresh and try again.", model.Error);
        AssertNothingApproved(db, model, holds);
        // Fresh state for the re-render: both holds are still listed as waiting for approval.
        Assert.Equal([1L, 2L], model.ProposedHolds.Select(hold => hold.MaterialReservationId).Order());
        Assert.True(model.ShowApproveAllHolds);
    }

    [Fact]
    public async Task Approve_all_holds_shows_an_unavailable_item_as_the_error_and_approves_nothing()
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db, (1, NestId, ReservationStatus.Proposed), (2, NestId, ReservationStatus.Proposed));
        holds[1].InventoryItem!.Status = InventoryItemStatus.Quarantined;
        await db.SaveChangesAsync();
        var model = NewDetailsModel(db, NestWithoutSheets());
        model.CorrelationId = Guid.NewGuid();
        model.HoldApprovals = [Approval(holds[0]), Approval(holds[1])];

        var result = await model.OnPostApproveAllHoldsAsync(NestId);

        Assert.IsType<PageResult>(result);
        Assert.StartsWith("No holds were approved: Item 'SHEET-2' is no longer available", model.Error);
        Assert.All(holds, hold => Assert.Equal(ReservationStatus.Proposed, hold.Status));
        Assert.Equal(InventoryItemStatus.Available, holds[0].InventoryItem!.Status);
        Assert.False(model.TempData.ContainsKey("Message"));
        Assert.Empty(db.OperationLogs);
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData(null)]
    public async Task Approve_all_holds_rejects_a_missing_or_malformed_row_version(string? rowVersion)
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db, (1, NestId, ReservationStatus.Proposed));
        var model = NewDetailsModel(db, NestWithoutSheets());
        model.CorrelationId = Guid.NewGuid();
        model.HoldApprovals = [new NestHoldApprovalInput { MaterialReservationId = 1, RowVersionBase64 = rowVersion }];

        var result = await model.OnPostApproveAllHoldsAsync(NestId);

        Assert.IsType<PageResult>(result);
        Assert.StartsWith("No holds were approved:", model.Error);
        AssertNothingApproved(db, model, holds);
    }

    [Fact]
    public async Task Approve_all_holds_refuses_an_already_approved_hold_unless_it_is_the_same_submission_again()
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db, (1, NestId, ReservationStatus.Proposed), (2, NestId, ReservationStatus.Proposed));
        var correlationId = Guid.NewGuid();
        var first = NewDetailsModel(db, NestWithoutSheets());
        first.CorrelationId = correlationId;
        first.HoldApprovals = [Approval(holds[0]), Approval(holds[1])];
        Assert.IsType<RedirectToPageResult>(await first.OnPostApproveAllHoldsAsync(NestId));

        // A double submit of the same form replays the first result instead of reporting a failure.
        var replay = NewDetailsModel(db, NestWithoutSheets());
        replay.CorrelationId = correlationId;
        replay.HoldApprovals = [Approval(holds[0]), Approval(holds[1])];
        Assert.IsType<RedirectToPageResult>(await replay.OnPostApproveAllHoldsAsync(NestId));
        Assert.Equal("Approved 2 holds for nest N-1001 — ready for cutting.", replay.TempData["Message"]);
        Assert.Single(db.OperationLogs);

        // A new submission naming the approved holds is refused by the service.
        var again = NewDetailsModel(db, NestWithoutSheets());
        again.CorrelationId = Guid.NewGuid();
        again.HoldApprovals = [Approval(holds[0]), Approval(holds[1])];
        Assert.IsType<PageResult>(await again.OnPostApproveAllHoldsAsync(NestId));
        Assert.StartsWith("No holds were approved: Reservation 1 is Approved, not Proposed", again.Error);
        Assert.False(again.TempData.ContainsKey("Message"));
        Assert.Single(db.OperationLogs);
    }

    [Theory]
    [InlineData("Operator")]
    [InlineData("Viewer")]
    public async Task Approve_all_holds_is_forbidden_to_roles_that_cannot_approve(string role)
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db, (1, NestId, ReservationStatus.Proposed));
        var handler = NestWithoutSheets();
        var model = NewDetailsModel(db, handler, role);
        model.CorrelationId = Guid.NewGuid();
        model.HoldApprovals = [Approval(holds[0])];

        var result = await model.OnPostApproveAllHoldsAsync(NestId);

        Assert.IsType<ForbidResult>(result);
        Assert.Empty(handler.Requests);
        AssertNothingApproved(db, model, holds);
    }

    [Fact]
    public async Task Approve_all_holds_returns_not_found_for_an_unknown_nest_and_reports_an_unreachable_OpenNest()
    {
        await using var db = CreateDb();
        var holds = await SeedNestHoldsAsync(db, (1, NestId, ReservationStatus.Proposed));
        var missing = NewDetailsModel(db, new RoutingHandler().Add($"api/nests/{NestId}", HttpStatusCode.NotFound, ""));
        missing.HoldApprovals = [Approval(holds[0])];
        var unreachable = NewDetailsModel(db, new RoutingHandler().Add($"api/nests/{NestId}", HttpStatusCode.InternalServerError, ""));
        unreachable.HoldApprovals = [Approval(holds[0])];

        Assert.IsType<NotFoundResult>(await missing.OnPostApproveAllHoldsAsync(NestId));
        Assert.IsType<PageResult>(await unreachable.OnPostApproveAllHoldsAsync(NestId));

        Assert.Equal("OpenNest nests could not be reached.", unreachable.Error);
        AssertNothingApproved(db, unreachable, holds);
    }

    [Fact]
    public void Nest_holds_carry_the_OpenNest_nest_id_and_name()
    {
        var requests = NestHoldPlanner.BuildHoldRequests(NestId, "N-1001",
            [PlannedHold(5), PlannedHold(5), PlannedHold(9)]);

        Assert.Equal([5L, 5L, 9L], requests.Select(x => x.InventoryItemId));
        Assert.All(requests, request =>
        {
            Assert.Equal(NestId, request.OpenNestNestId);
            Assert.Equal("N-1001", request.NestName);
        });
    }

    [Fact]
    public void Navigation_links_authorized_users_to_nests()
    {
        var layout = File.ReadAllText(Path.Combine(RepositoryRoot, "MaterialLedger.Web", "Pages", "Shared", "_PrimaryNav.cshtml"));
        var home = ReadPage("Index.cshtml");

        Assert.Contains("<a asp-page=\"/Nests/Index\">Nests</a>", layout);
        Assert.Matches("asp-page=\"/Nests/Index\">(<span>[^<]*</span>)?Nests</a>", home);
    }

    private static void AssertNothingApproved(MaterialLedgerDbContext db, DetailsModel model, IEnumerable<MaterialReservation> holds)
    {
        Assert.All(holds, hold =>
        {
            Assert.Equal(ReservationStatus.Proposed, hold.Status);
            Assert.Null(hold.ApprovedBy);
            Assert.Equal(InventoryItemStatus.Available, hold.InventoryItem!.Status);
        });
        Assert.False(model.TempData.ContainsKey("Message"));
        Assert.Empty(db.OperationLogs);
    }

    private static NestHoldApprovalInput Approval(MaterialReservation hold) =>
        new() { MaterialReservationId = hold.MaterialReservationId, RowVersionBase64 = Convert.ToBase64String(hold.RowVersion) };

    private static RoutingHandler NestWithoutSheets() => new RoutingHandler()
        .Add($"api/nests/{NestId}/sheets", HttpStatusCode.NotFound, "")
        .Add($"api/nests/{NestId}", HttpStatusCode.OK, NestJson("toBeCut"));

    // One full sheet per hold (SHEET-<id>), so approving a hold reserves its own item.
    private static async Task<List<MaterialReservation>> SeedNestHoldsAsync(
        MaterialLedgerDbContext db, params (long Id, Guid? NestId, ReservationStatus Status)[] holds)
    {
        var user = new AppUser { AppUserId = 7, Username = "manager", DisplayName = "Manager", PasswordHash = "hash" };
        var spec = new MaterialSpec { MaterialSpecId = 1, MaterialFamily = "Steel", DisplayName = "Steel", ThicknessIn = .25m, IsActive = true };
        var location = new InventoryLocation { InventoryLocationId = 1, LocationCode = "S-1", DisplayName = "Shelf 1", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        var rows = holds.Select(hold => new MaterialReservation
        {
            MaterialReservationId = hold.Id, OpenNestNestId = hold.NestId, NestName = hold.NestId is null ? null : "N-1001", Status = hold.Status,
            Equipment = ReservationEquipment.Laser, CreatedAtUtc = DateTime.UtcNow, CreatedByUser = user, RowVersion = [1, (byte)hold.Id],
            InventoryItem = new InventoryItem
            {
                InventoryItemId = hold.Id, PublicItemCode = $"SHEET-{hold.Id}", MaterialSpec = spec, InventoryLocation = location,
                ItemKind = InventoryItemKind.FullSheet, Status = InventoryItemStatus.Available, QuantityOnHand = 1,
                ShapeClassification = ShapeClassification.Rectangular, LastObservedAtUtc = DateTime.UtcNow, LastObservedByUser = user,
            },
        }).ToList();
        db.MaterialReservations.AddRange(rows);
        await db.SaveChangesAsync();
        return rows;
    }

    private static NestPlannedHold PlannedHold(long itemId) =>
        new(new NestSheetSlot(48, 96, null, null, null), itemId, $"ITEM-{itemId}", "S-1", 48, 96, "Steel", 0, null, false);

    // Rule Steel|HR accepts Steel HR first, then Steel A1011 P&O. DROP-1182 is the HR drop the
    // nest was programmed on; DROP-2 and PO-SHEET are P&O substitutes.
    private static async Task SeedRuleStockAsync(MaterialLedgerDbContext db)
    {
        var user = new AppUser { AppUserId = 7, Username = "manager", DisplayName = "Manager", PasswordHash = "hash" };
        var hr = new MaterialSpec { MaterialSpecId = 21, MaterialFamily = "Steel", Grade = "HR", DisplayName = "Steel HR 1/4", ThicknessIn = .25m, IsActive = true };
        var po = new MaterialSpec { MaterialSpecId = 22, MaterialFamily = "Steel", Grade = "A1011", Finish = "P&O", DisplayName = "Steel A1011 P&O 1/4", ThicknessIn = .25m, IsActive = true };
        var location = new InventoryLocation { InventoryLocationId = 1, LocationCode = "S-1", DisplayName = "Shelf 1", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        InventoryItem Item(long id, string code, MaterialSpec spec, decimal width, decimal length) => new()
        {
            InventoryItemId = id, PublicItemCode = code, MaterialSpec = spec, InventoryLocation = location, ItemKind = InventoryItemKind.Drop,
            Status = InventoryItemStatus.Available, QuantityOnHand = 1, UsableWidthIn = width, UsableLengthIn = length,
            ShapeClassification = ShapeClassification.Rectangular, LastObservedAtUtc = DateTime.UtcNow, LastObservedByUser = user,
        };
        db.InventoryItems.AddRange(
            Item(1, "DROP-1182", hr, 30, 52.5m),
            Item(2, "DROP-2", po, 52.5m, 30),
            Item(3, "PO-SHEET", po, 48, 96));
        db.OpenNestAcceptanceRules.Add(new OpenNestAcceptanceRule
        {
            ExternalKey = OpenNestMaterialKey.ForRule("Steel", "HR"), UpdatedBy = 7,
            Entries =
            [
                new OpenNestAcceptanceEntry { Rank = 1, MaterialFamily = "Steel", Grade = "HR" },
                new OpenNestAcceptanceEntry { Rank = 2, MaterialFamily = "Steel", Grade = "A1011", Finish = "P&O" },
            ],
        });
        await db.SaveChangesAsync();
    }

    private static async Task SeedMappingAsync(MaterialLedgerDbContext db)
    {
        var steel = new MaterialSpec { MaterialSpecId = 11, MaterialFamily = "Steel", Grade = "A36", DisplayName = "Steel A36 1/4", ThicknessIn = .25m, IsActive = true };
        var decoy = new MaterialSpec { MaterialSpecId = 12, MaterialFamily = "Steel", Grade = "A36", DisplayName = "Decoy", ThicknessIn = .25m, IsActive = true };
        db.MaterialSpecs.AddRange(steel, decoy);
        var key = OpenNestMaterialKey.For("Steel", "A36", .25m);
        db.MaterialSpecExternalMappings.AddRange(
            new MaterialSpecExternalMapping { MaterialSpecExternalMappingId = 1, MaterialSpec = decoy, ExternalSystem = "Other", ExternalKey = key, Status = ExternalMappingStatus.Approved },
            new MaterialSpecExternalMapping { MaterialSpecExternalMappingId = 2, MaterialSpec = steel, ExternalSystem = "OpenNest", ExternalKey = key, Status = ExternalMappingStatus.Approved });
        await db.SaveChangesAsync();
    }

    private static DetailsModel NewDetailsModel(MaterialLedgerDbContext db, RoutingHandler handler, string role = "Manager")
    {
        var operationLog = new OperationLogGuard(db);
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "7"), new Claim(ClaimTypes.Role, role)], "test")),
        };
        return new DetailsModel(
            CreateClient(handler), db, new InventoryQueryService(db, 90), new OpenNestMaterialMappingService(db, operationLog),
            new OpenNestAcceptanceRuleService(db, operationLog),
            new ReservationService(db, operationLog, 90), new OpeningBalanceService(db, operationLog))
        {
            PageContext = new PageContext { HttpContext = httpContext },
            TempData = new TempDataDictionary(httpContext, new DictionaryTempDataProvider()),
        };
    }

    private sealed class DictionaryTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static IndexModel NewIndexModel(OpenNestClient client) =>
        new(client, new OpenNestCutNestService(client), new NestOpenHoldQueryService(CreateDb()));

    // The in-memory provider has no transactions; the hold services open one, so let it be a no-op here.
    private static MaterialLedgerDbContext CreateDb() => new(new DbContextOptionsBuilder<MaterialLedgerDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

    private static string NestJson(string status, string material = "Steel", string grade = "A36", double thickness = 0.25) => $$"""
        {"id":"{{NestId}}","revision":3,"deleted":false,"name":"N-1001","customer":"Acme",
         "dateCreated":"2026-10-01T08:30:00Z","dateModified":"2026-10-02T09:00:00Z",
         "material":"{{material}}","materialGrade":"{{grade}}","thickness":{{thickness.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"status":"{{status}}",
         "plateCount":3,"partCount":10,"comments":null,"madeBy":"aj","fileSize":1,"savedAt":"2026-10-02T09:00:00Z"}
        """;

    private static OpenNestClient CreateClient(RoutingHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://opennest.test/") });

    /// <summary>Answers by path prefix, first match wins, so register longer paths first.</summary>
    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly List<(string Path, HttpStatusCode Status, string Body)> routes = [];
        public List<string> Requests { get; } = [];

        public RoutingHandler Add(string path, HttpStatusCode status, string body)
        {
            routes.Add(("/" + path, status, body));
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri!.PathAndQuery;
            Requests.Add(pathAndQuery);
            var route = routes.First(r => request.RequestUri.AbsolutePath.StartsWith(r.Path, StringComparison.Ordinal));
            return Task.FromResult(new HttpResponseMessage(route.Status)
            {
                Content = new StringContent(route.Body, Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>The text from the first <paramref name="start"/> up to the next <paramref name="end"/> after it.</summary>
    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"'{start}' not found");
        var to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to >= 0, $"'{end}' not found after '{start}'");
        return text[from..to];
    }

    private static int Count(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    // Page routes such as asp-page="/Closeout/Nest" are addresses, not wording the user reads.
    private static string StripPagePaths(string markup) =>
        System.Text.RegularExpressions.Regex.Replace(markup, "asp-page=\"[^\"]*\"", "");

    private static string ReadPage(params string[] pathSegments) => File.ReadAllText(
        Path.Combine(new[] { RepositoryRoot, "MaterialLedger.Web", "Pages" }.Concat(pathSegments).ToArray()));

    private static string RepositoryRoot => Path.GetFullPath("../../../../", AppContext.BaseDirectory);
}
