using System.Reflection;
using System.Security.Claims;
using MaterialLedger.Data;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Materials;
using MaterialLedger.Data.Models;
using MaterialLedger.Web.Authorization;
using MaterialLedger.Web.Pages.Materials.OpenNestRules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

public sealed class OpenNestRuleInputTests
{
    [Theory]
    [InlineData("0.0598", "Steel", 0.0598, null)]
    [InlineData(".25 in", "Steel", 0.25, null)]
    [InlineData("0.25\"", "Steel", 0.25, null)]
    [InlineData("3/16", "Steel", 0.1875, null)]
    [InlineData("1 1/4", "Steel", 1.25, null)]
    [InlineData("16ga", "Steel", 0.0598, "16ga")]
    [InlineData("16 Gauge", "steel", 0.0598, "16ga")]
    [InlineData("3ga", "Steel", 0.2391, "3ga")]
    [InlineData("16ga", "Aluminum", 0.0508, "16ga")]
    [InlineData("16ga", "Stainless Steel", 0.0625, "16ga")]
    public void ThicknessInput_reads_inches_fractions_and_gauges_for_the_material(string text, string material, double expectedIn, string? expectedGauge)
    {
        Assert.True(ThicknessInput.TryParse(text, material, out var thicknessIn, out var gauge));
        Assert.Equal((decimal)expectedIn, thicknessIn);
        Assert.Equal(expectedGauge, gauge);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("thick")]
    [InlineData("1/0")]
    [InlineData("99ga")]
    public void ThicknessInput_rejects_text_that_is_not_a_positive_thickness(string text) =>
        Assert.False(ThicknessInput.TryParse(text, "Steel", out _, out _));

    [Fact]
    public void Entry_catalog_key_round_trips_family_grade_and_finish_with_blanks()
    {
        var entry = new OpenNestEntryInput { CatalogKey = "Steel|A36|" };
        Assert.Equal(("Steel", "A36", (string?)null), (entry.MaterialFamily, entry.Grade, entry.Finish));
        Assert.Equal("Steel|A36|", entry.CatalogKey);

        entry.CatalogKey = "Steel|A1011|HR";
        Assert.Equal(("Steel", "A1011", "HR"), (entry.MaterialFamily, entry.Grade, entry.Finish));

        entry.CatalogKey = null;
        Assert.Null(entry.MaterialFamily);
        Assert.Null(entry.CatalogKey);
    }

    [Fact]
    public void Rule_and_mapping_keys_split_back_into_the_parts_ForRule_normalized()
    {
        var key = OpenNestMaterialKey.ForRule("  Mild  Steel ", "HR P&O");
        var (material, grade) = OpenNestRuleDisplay.SplitRuleKey(key);
        Assert.Equal(key, OpenNestMaterialKey.ForRule(material, grade));

        var row = OpenNestRuleDisplay.Override(new MaterialSpecExternalMapping { ExternalKey = OpenNestMaterialKey.For("Steel", "", .25m) });
        Assert.Equal(("steel", "", "0.25", "steel|"), (row.Material, row.Grade, row.Thickness, row.RuleKey));
    }

    [Fact]
    public void Viewing_needs_a_sign_in_and_changing_rules_needs_the_exact_mapping_roles()
    {
        Assert.Null(typeof(IndexModel).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Null(typeof(DetailsModel).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Equal(MaterialLedgerPolicies.RequireProgrammerOrManager, typeof(EditModel).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
    }
}

[Trait("Category", "Integration")]
public sealed class OpenNestRulePageModelTests : IClassFixture<SqlServerTestDatabaseFixture>
{
    private readonly SqlServerTestDatabaseFixture _fixture;
    public OpenNestRulePageModelTests(SqlServerTestDatabaseFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Edit_saves_a_new_rule_in_the_order_rows_were_moved_to()
    {
        await using var db = _fixture.CreateContext();
        var (user, family) = await SeedAsync(db);
        var material = $"Order {family}";
        var page = NewEdit(db, user);
        page.Material = $"  {material} ";
        page.Grade = "HR";
        page.CorrelationId = Guid.NewGuid();
        page.Entries =
        [
            new() { CatalogKey = $"{family}|A36|" , MinThicknessIn = .1875m },
            new() { CatalogKey = $"{family}|A1011|HR", MaxThicknessIn = .1345m },
        ];

        await page.OnPostMoveDownAsync(0);
        Assert.Equal("A1011", page.Entries[0].Grade);
        await page.OnPostAddAsync();
        await page.OnPostRemoveAsync(2);
        var result = await page.OnPostSaveAsync();

        Assert.Null(page.Error);
        var redirect = Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal("Details", redirect.PageName);
        var rule = await db.OpenNestAcceptanceRules.AsNoTracking().Include(x => x.Entries)
            .SingleAsync(x => x.ExternalKey == OpenNestMaterialKey.ForRule(material, "HR"));
        Assert.Equal(rule.OpenNestAcceptanceRuleId, redirect.RouteValues!["id"]);
        Assert.Equal(new (int, string, decimal?, decimal?)[] { (1, "A1011", null, .1345m), (2, "A36", .1875m, null) },
            rule.Entries.OrderBy(e => e.Rank).Select(e => (e.Rank, e.Grade!, e.MinThicknessIn, e.MaxThicknessIn)));
        Assert.Null(rule.Entries.Single(e => e.Rank == 2).Finish);
        Assert.Equal(user.AppUserId, rule.UpdatedBy);
    }

    [Fact]
    public async Task Edit_reorders_an_existing_rule_and_keeps_its_stored_material_and_grade()
    {
        await using var db = _fixture.CreateContext();
        var (user, family) = await SeedAsync(db);
        var material = $"Reorder {family}";
        var service = new OpenNestAcceptanceRuleService(db, new OperationLogGuard(db));
        await service.SaveAsync(Guid.NewGuid(), new SaveOpenNestAcceptanceRuleRequest(material, "HR",
            [new(family, "A1011", "HR"), new(family, "A36", null)]), user.AppUserId);
        var ruleId = await RuleIdAsync(db, material, "HR");

        var page = NewEdit(db, user);
        page.Id = ruleId;
        await page.OnGetAsync();
        Assert.Equal(OpenNestMaterialKey.ForRule(material, "HR"), OpenNestMaterialKey.ForRule(page.Material!, page.Grade));
        Assert.Equal(new[] { $"{family}|A1011|HR", $"{family}|A36|" }, page.Entries.Select(e => e.CatalogKey));
        Assert.Contains(page.Catalog, o => o.CatalogKey == $"{family}|A36|" && o.Sizes == 1);

        page.Material = "Renamed";
        page.Grade = "CR";
        await page.OnPostMoveUpAsync(1);
        Assert.IsType<RedirectToPageResult>(await page.OnPostSaveAsync());

        Assert.False(await db.OpenNestAcceptanceRules.AnyAsync(x => x.ExternalKey == OpenNestMaterialKey.ForRule("Renamed", "CR")));
        var grades = await db.OpenNestAcceptanceEntries.AsNoTracking().Where(x => x.OpenNestAcceptanceRuleId == ruleId)
            .OrderBy(x => x.Rank).Select(x => x.Grade).ToListAsync();
        Assert.Equal(new[] { "A36", "A1011" }, grades);
    }

    [Fact]
    public async Task Edit_rejects_a_missing_material_unchosen_rows_duplicates_bad_ranges_and_an_existing_rule()
    {
        await using var db = _fixture.CreateContext();
        var (user, family) = await SeedAsync(db);
        var material = $"Invalid {family}";
        var service = new OpenNestAcceptanceRuleService(db, new OperationLogGuard(db));
        await service.SaveAsync(Guid.NewGuid(), new SaveOpenNestAcceptanceRuleRequest($"{material} taken", "", [new(family, "A36", null)]), user.AppUserId);
        var takenId = await RuleIdAsync(db, $"{material} taken", "");

        async Task<EditModel> SaveAsync(string? name, params OpenNestEntryInput[] entries)
        {
            var page = NewEdit(db, user);
            page.Material = name;
            page.CorrelationId = Guid.NewGuid();
            page.Entries = entries.ToList();
            Assert.IsType<PageResult>(await page.OnPostSaveAsync());
            Assert.NotNull(page.Error);
            return page;
        }

        await SaveAsync(" ", new OpenNestEntryInput { CatalogKey = $"{family}|A36|" });
        await SaveAsync(material, new OpenNestEntryInput());
        await SaveAsync(material, new OpenNestEntryInput { CatalogKey = $"{family}|A36|" }, new OpenNestEntryInput { CatalogKey = $"{family.ToUpperInvariant()}|a36|" });
        await SaveAsync(material, new OpenNestEntryInput { CatalogKey = $"{family}|A36|", MinThicknessIn = .5m, MaxThicknessIn = .25m });
        await SaveAsync(material, new OpenNestEntryInput { CatalogKey = $"{family}|A36|", MinThicknessIn = 0m });
        var taken = await SaveAsync($"  {material.ToUpperInvariant()}   TAKEN", new OpenNestEntryInput { CatalogKey = $"{family}|A1011|HR" });

        Assert.Equal(takenId, taken.ExistingRuleId);
        Assert.False(await db.OpenNestAcceptanceRules.AnyAsync(x => x.ExternalKey == OpenNestMaterialKey.ForRule(material, null)));
        Assert.Equal("A36", await db.OpenNestAcceptanceEntries.Where(x => x.OpenNestAcceptanceRuleId == takenId).Select(x => x.Grade).SingleAsync());
    }

    [Fact]
    public async Task Details_previews_a_gauge_through_the_shared_resolution_with_the_exact_mapping_first()
    {
        await using var db = _fixture.CreateContext();
        var (user, family) = await SeedAsync(db);
        var material = $"Preview {family}";
        var po = new MaterialSpec { MaterialFamily = family, Grade = "A1011", Finish = "P&O", ThicknessIn = .0598m, GaugeLabel = "16ga", DisplayName = $"{family} P&O 16ga", IsActive = true };
        db.Add(po);
        db.MaterialSpecExternalMappings.Add(new MaterialSpecExternalMapping
        {
            ExternalSystem = "OpenNest", ExternalKey = OpenNestMaterialKey.For(material, "HR", .0598m), MaterialSpec = po, Status = ExternalMappingStatus.Approved,
        });
        await db.SaveChangesAsync();
        var service = new OpenNestAcceptanceRuleService(db, new OperationLogGuard(db));
        await service.SaveAsync(Guid.NewGuid(), new SaveOpenNestAcceptanceRuleRequest(material, "HR",
            [new(family, "A1011", "HR"), new(family, "A1011", "P&O"), new(family, "A36", null, .1875m)]), user.AppUserId);
        var page = new DetailsModel(db, service) { PageContext = NewPageContext(user.AppUserId, "Operator"), Thickness = "16ga" };

        Assert.IsType<PageResult>(await page.OnGetAsync(await RuleIdAsync(db, material, "HR")));

        Assert.Null(page.Error);
        Assert.Equal(.0598m, page.PreviewThicknessIn);
        Assert.Equal("16ga", page.PreviewGaugeLabel);
        Assert.False(page.CanEdit);
        Assert.Equal(new[] { 0, 1, 2, 3 }, page.Preview.Select(r => r.Rank));
        Assert.Equal(po.MaterialSpecId, page.Preview[0].Specs.Single().MaterialSpecId);
        Assert.Equal($"{family} A1011 HR 16ga", page.Preview[1].Specs.Single().DisplayName);
        Assert.Empty(page.Preview[2].Specs); // P&O already offered at rank 0
        Assert.Empty(page.Preview[3].Specs);
        Assert.False(page.Preview[3].InRange);
        Assert.Equal("0.0598", Assert.Single(page.Overrides).Thickness);

        var bad = new DetailsModel(db, service) { PageContext = NewPageContext(user.AppUserId, "Operator"), Thickness = "thick" };
        await bad.OnGetAsync(await RuleIdAsync(db, material, "HR"));
        Assert.NotNull(bad.Error);
        Assert.Empty(bad.Preview);
    }

    [Fact]
    public async Task Index_lists_rules_and_overrides_and_only_programmers_or_managers_delete()
    {
        await using var db = _fixture.CreateContext();
        var (user, family) = await SeedAsync(db);
        var material = $"Index {family}";
        var service = new OpenNestAcceptanceRuleService(db, new OperationLogGuard(db));
        await service.SaveAsync(Guid.NewGuid(), new SaveOpenNestAcceptanceRuleRequest(material, "HR", [new(family, "A36", null)]), user.AppUserId);
        var ruleId = await RuleIdAsync(db, material, "HR");

        var reader = new IndexModel(db, service) { PageContext = NewPageContext(user.AppUserId, "Operator"), CorrelationId = Guid.NewGuid() };
        await reader.OnGetAsync(null);
        Assert.Contains(reader.Rules, r => r.OpenNestAcceptanceRuleId == ruleId && r.Entries.Count == 1);
        Assert.False(reader.CanEdit);
        Assert.IsType<ForbidResult>(await reader.OnPostDeleteAsync(ruleId));
        Assert.True(await db.OpenNestAcceptanceRules.AnyAsync(x => x.OpenNestAcceptanceRuleId == ruleId));

        var programmer = new IndexModel(db, service) { PageContext = NewPageContext(user.AppUserId, "Programmer"), CorrelationId = Guid.NewGuid() };
        var redirect = Assert.IsType<RedirectToPageResult>(await programmer.OnPostDeleteAsync(ruleId));
        Assert.Equal(OpenNestRuleDisplay.Name(material.ToLowerInvariant(), "hr"), redirect.RouteValues!["deleted"]);
        Assert.False(await db.OpenNestAcceptanceRules.AnyAsync(x => x.OpenNestAcceptanceRuleId == ruleId));

        var again = new IndexModel(db, service) { PageContext = NewPageContext(user.AppUserId, "Manager"), CorrelationId = Guid.NewGuid() };
        Assert.IsType<PageResult>(await again.OnPostDeleteAsync(ruleId));
        Assert.NotNull(again.Error);
    }

    private EditModel NewEdit(MaterialLedgerDbContext db, AppUser user) =>
        new(db, new OpenNestAcceptanceRuleService(db, new OperationLogGuard(db))) { PageContext = NewPageContext(user.AppUserId, "Manager") };

    private static PageContext NewPageContext(int userId, string role) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(ClaimTypes.Role, role)], "test")),
        },
    };

    private static Task<long> RuleIdAsync(MaterialLedgerDbContext db, string material, string? grade) =>
        db.OpenNestAcceptanceRules.Where(x => x.ExternalKey == OpenNestMaterialKey.ForRule(material, grade))
            .Select(x => x.OpenNestAcceptanceRuleId).SingleAsync();

    private static async Task<(AppUser User, string Family)> SeedAsync(MaterialLedgerDbContext db)
    {
        var user = new AppUser { Username = $"rule-{Guid.NewGuid():N}", DisplayName = "Rule Editor", PasswordHash = "hash", Role = AppUserRole.Manager };
        var family = $"Fam-{Guid.NewGuid():N}"[..20];
        db.Add(user);
        db.AddRange(
            new MaterialSpec { MaterialFamily = family, Grade = "A1011", Finish = "HR", ThicknessIn = .0598m, GaugeLabel = "16ga", DisplayName = $"{family} A1011 HR 16ga", IsActive = true },
            new MaterialSpec { MaterialFamily = family, Grade = "A36", ThicknessIn = .25m, GaugeLabel = "1/4", DisplayName = $"{family} A36 1/4", IsActive = true });
        await db.SaveChangesAsync();
        return (user, family);
    }
}

public sealed class OpenNestRulePresentationTests
{
    [Fact]
    public void Navigation_links_every_signed_in_user_to_the_rules_outside_the_role_gates()
    {
        var layout = ReadPage("Shared", "_Layout.cshtml");
        const string link = "<a asp-page=\"/Materials/OpenNestRules/Index\">OpenNest material rules</a>";

        Assert.Equal(2, CountOccurrences(layout, link));
        var gate = "@if (User.IsInRole(\"Programmer\") || User.IsInRole(\"Manager\"))";
        var gateStart = layout.IndexOf(gate, StringComparison.Ordinal);
        var gateEnd = layout.IndexOf('}', layout.IndexOf('{', gateStart + gate.Length));
        Assert.True(layout.IndexOf(link, StringComparison.Ordinal) > gateEnd);
        Assert.Contains("asp-page=\"/Materials/OpenNestRules/Index\">OpenNest material rules</a>", ReadPage("Materials", "Index.cshtml"));
    }

    [Fact]
    public void Rules_index_shows_ranked_entries_and_exact_mappings_as_rank_0_overrides()
    {
        var index = ReadPage("Materials", "OpenNestRules", "Index.cshtml");

        Assert.Contains("class=\"opennest-rule-entries\"", index);
        Assert.Contains("OpenNestRuleDisplay.Range(entry.MinThicknessIn, entry.MaxThicknessIn)", index);
        Assert.Contains("Rank 0 overrides", index);
        Assert.Contains("@if (Model.CanEdit)", index);
        Assert.Contains("asp-page-handler=\"Delete\"", index);
        Assert.Contains("name=\"CorrelationId\" value=\"@Guid.NewGuid()\"", index);
        Assert.Contains("onsubmit=\"return confirm(this.dataset.confirm)\"", index);
        Assert.Contains("role=\"status\"", index);
    }

    [Fact]
    public void Rule_editor_uses_the_shared_dependent_select_and_server_side_row_moves()
    {
        var edit = ReadPage("Materials", "OpenNestRules", "Edit.cshtml");

        Assert.Contains("<script src=\"~/js/dependent-select.js\" asp-append-version=\"true\"></script>", edit);
        Assert.Contains("initDependentSelect(row.querySelector('.opennest-entry-family'), row.querySelector('.opennest-entry-grade'), 'family')", edit);
        Assert.Contains("asp-for=\"Entries[i].CatalogKey\"", edit);
        Assert.Contains("data-family=\"@option.MaterialFamily\"", edit);
        Assert.Contains("asp-page-handler=\"MoveUp\"", edit);
        Assert.Contains("asp-page-handler=\"MoveDown\"", edit);
        Assert.Contains("asp-page-handler=\"Remove\"", edit);
        Assert.Contains("asp-page-handler=\"Add\" formnovalidate", edit);
        Assert.Contains("asp-for=\"CorrelationId\"", edit);
        Assert.Contains("readonly=\"@(!Model.IsNew)\"", edit);
    }

    [Fact]
    public void Rule_preview_takes_inches_fractions_or_gauges_and_explains_empty_ranks()
    {
        var details = ReadPage("Materials", "OpenNestRules", "Details.cshtml");
        var model = File.ReadAllText(Path.Combine(RepositoryRoot, "MaterialLedger.Web", "Pages", "Materials", "OpenNestRules", "Details.cshtml.cs"));

        Assert.Contains("list=\"opennest-gauges\"", details);
        Assert.Contains("Outside this entry's thickness range", details);
        Assert.Contains("Nothing new at this thickness", details);
        Assert.Contains("rules.ResolveAsync(", model);
        Assert.DoesNotContain("NestingStockQueryService.Matching", model);
    }

    [Fact]
    public void Rule_styles_are_part_of_the_effective_app_css_with_a_single_column_on_mobile()
    {
        var css = CssTestHelper.ReadEffectiveAppCss();

        Assert.Matches("\\.opennest-rule-grid\\s*\\{[\\s\\S]*?display: grid", css);
        Assert.Matches("@media \\(max-width: 720px\\)[\\s\\S]*?\\.opennest-rule-grid\\s*\\{[\\s\\S]*?grid-template-columns: 1fr", css);
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        for (var i = source.IndexOf(value, StringComparison.Ordinal); i >= 0; i = source.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static string ReadPage(params string[] pathSegments) => File.ReadAllText(
        Path.Combine(new[] { RepositoryRoot, "MaterialLedger.Web", "Pages" }.Concat(pathSegments).ToArray()));

    private static string RepositoryRoot => Path.GetFullPath("../../../../", AppContext.BaseDirectory);
}
