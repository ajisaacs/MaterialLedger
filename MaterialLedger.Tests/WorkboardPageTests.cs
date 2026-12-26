using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using MaterialLedger.Data;
using MaterialLedger.Data.Models;
using MaterialLedger.Web.Services;
using MaterialLedger.Web.Shared;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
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

/// <summary>The rendered workboard: the real app in-process, in-memory database, test sign-in, stand-in OpenNest.</summary>
public sealed class WorkboardPageTests
{
    private static readonly Guid Nest = Guid.Parse("00000000-0000-0000-0000-0000000000c3");
    private const string WaitingCutsHeading = "Cuts waiting for a result";
    private const string ReadyForCuttingLink = "href=\"/Reservations?Status=Approved\"";

    [Theory]
    [InlineData("Operator")]
    [InlineData("Manager")]
    public async Task Operators_and_managers_go_straight_from_a_waiting_cut_to_its_cut_result_form(string role)
    {
        await using var factory = new WorkboardFactory(NestIsCut);
        await factory.SeedAsync(Hold(41, Nest), Hold(42, Nest), Hold(43));
        using var client = factory.CreateClientFor(role);

        var html = await GetWorkboardAsync(client);

        Assert.Contains(WaitingCutsHeading, html);
        // One nest and one single hold, each once in the table and once as a card.
        Assert.Equal(2, Regex.Matches(html, $"href=\"/Closeout/Nest/{Nest}\">Record cut result</a>").Count);
        Assert.Equal(2, Regex.Matches(html, "href=\"/Closeout/Details/43\">Record cut result</a>").Count);
        Assert.DoesNotContain("/Closeout/Details/41", html);
        Assert.Contains(">2 open</span>", html);
        Assert.Contains("href=\"/Closeout\">All cut results</a>", html);
        Assert.DoesNotContain(ReadyForCuttingLink, html);
        Assert.DoesNotContain("AwaitingCloseout", html);
        // Nest row in table and card, plus both nest holds in the recent activity table and cards.
        Assert.Equal(6, Regex.Matches(html, "class=\"nest-cut-marker\"").Count);
        Assert.Single(factory.OpenNest.Requests);

        foreach (var path in new[] { $"/Closeout/Nest/{Nest}", "/Closeout/Details/43" })
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Programmers_cannot_record_results_so_they_keep_the_ready_for_cutting_row()
    {
        await using var factory = new WorkboardFactory(NestIsCut);
        await factory.SeedAsync(Hold(41, Nest), Hold(42, Nest), Hold(43));
        using var client = factory.CreateClientFor("Programmer");

        var html = await GetWorkboardAsync(client);

        Assert.DoesNotContain(WaitingCutsHeading, html);
        Assert.DoesNotContain("Record cut result</a>", MainColumn(html));
        Assert.Contains(ReadyForCuttingLink, html);
        Assert.Contains(">3 open</span>", html);
    }

    [Fact]
    public async Task Waiting_cuts_beyond_the_limit_are_counted_in_the_link_to_all_cut_results()
    {
        await using var factory = new WorkboardFactory(NestIsCut);
        await factory.SeedAsync(Enumerable.Range(41, 10).Select(id => Hold(id)).ToArray());
        using var client = factory.CreateClientFor("Operator");

        var html = await GetWorkboardAsync(client);

        Assert.Equal(WorkQueueQueryService.WaitingCutLimit * 2, Regex.Matches(html, "\">Record cut result</a>").Count(match => match.Index < html.IndexOf("Recent activity", StringComparison.Ordinal)
            && match.Index > html.IndexOf(WaitingCutsHeading, StringComparison.Ordinal)));
        Assert.Contains(">All cut results (10 cuts waiting)</a>", html);
        Assert.Contains(">10 open</span>", html);
    }

    [Theory]
    [InlineData("Operator", true, false)]
    [InlineData("Programmer", false, true)]
    [InlineData("Manager", true, true)]
    public async Task Menu_offers_each_role_only_the_pages_it_can_open(string role, bool recordsCuts, bool managesStock)
    {
        await using var factory = new WorkboardFactory(NestIsCut);
        using var client = factory.CreateClientFor(role);

        var html = await GetWorkboardAsync(client);

        // Once in the sidebar and once in the phone menu.
        Assert.Equal(2, Regex.Matches(html, ">Racks</a>").Count);
        Assert.Equal(recordsCuts ? 2 : 0, Regex.Matches(html, ">Cut results</a>").Count);
        foreach (var label in new[] { "Order material", "Vendors" })
            Assert.Equal(managesStock ? 2 : 0, Regex.Matches(html, $">{label}</a>").Count);
        var count = await client.GetAsync("/Census/NewOpeningBalance");
        Assert.Equal(managesStock ? HttpStatusCode.OK : HttpStatusCode.Forbidden, count.StatusCode);
    }

    [Fact]
    public async Task Workboard_says_when_no_cut_is_waiting()
    {
        await using var factory = new WorkboardFactory(NestIsCut);
        using var client = factory.CreateClientFor("Operator");

        var html = await GetWorkboardAsync(client);

        Assert.Contains("No cuts are waiting for a result.", html);
        Assert.Contains(">All clear</span>", html);
    }

    [Fact]
    public async Task Waiting_cuts_stay_listed_when_OpenNest_is_down()
    {
        await using var factory = new WorkboardFactory(_ => throw new HttpRequestException("down"));
        await factory.SeedAsync(Hold(41, Nest));
        using var client = factory.CreateClientFor("Operator");

        var html = await GetWorkboardAsync(client);

        Assert.Single(Regex.Matches(html, Regex.Escape(NestHoldFlagDisplay.StatusUnavailableNotice)));
        Assert.Contains($"href=\"/Closeout/Nest/{Nest}\">Record cut result</a>", html);
        Assert.DoesNotContain("class=\"nest-cut-marker\"", html);
    }

    private static async Task<string> GetWorkboardAsync(HttpClient client) =>
        WebUtility.HtmlDecode(await client.GetStringAsync("/"));

    private static string MainColumn(string html)
    {
        var start = html.IndexOf("<div class=\"workboard-main\">", StringComparison.Ordinal);
        return html[start..html.IndexOf("<aside class=\"workboard-aside\"", StringComparison.Ordinal)];
    }

    private static HttpResponseMessage NestIsCut(HttpRequestMessage request) =>
        NestCutHoldsOpenTests.Json(NestCutHoldsOpenTests.NestJson(Guid.Parse(request.RequestUri!.Segments[^1]), "hasBeenCut"));

    private static MaterialReservation Hold(long id, Guid? nestId = null) => new()
    {
        MaterialReservationId = id,
        OpenNestNestId = nestId,
        NestName = nestId is null ? null : "N-300",
        ShopOpsJobId = nestId is null ? $"JOB-{id}" : null,
        Status = ReservationStatus.Approved,
        Equipment = ReservationEquipment.Laser,
        RowVersion = [1, 2, 3, (byte)id],
        CreatedAtUtc = DateTime.UtcNow
    };

    private sealed class WorkboardFactory(Func<HttpRequestMessage, HttpResponseMessage> openNest) : WebApplicationFactory<Program>
    {
        private readonly string _databaseName = $"workboard-{Guid.NewGuid():N}";

        public NestCutHoldsOpenTests.StubHandler OpenNest { get; } = new(openNest);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<MaterialLedgerDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<MaterialLedgerDbContext>>();
                services.RemoveAll<MaterialLedgerDbContext>();
                services.AddDbContext<MaterialLedgerDbContext>(options => options.UseInMemoryDatabase(_databaseName));
                services.RemoveAll<OpenNestClient>();
                services.AddScoped(_ => NestCutHoldsOpenTests.CreateClient(OpenNest));
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthenticationHandler.TestScheme;
                    options.DefaultChallengeScheme = TestAuthenticationHandler.TestScheme;
                    options.DefaultForbidScheme = TestAuthenticationHandler.TestScheme;
                }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.TestScheme, _ => { });
            });
        }

        public HttpClient CreateClientFor(string role)
        {
            var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Add(TestAuthenticationHandler.RoleHeader, role);
            return client;
        }

        public async Task SeedAsync(params MaterialReservation[] holds)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MaterialLedgerDbContext>();
            // High ids: the hosted app seeds its own users, locations and material specs at startup.
            var user = new AppUser { AppUserId = 7001, Username = "workboard", DisplayName = "Workboard", PasswordHash = "hash" };
            var item = new InventoryItem
            {
                InventoryItemId = 9001,
                PublicItemCode = "SHEET-9001",
                MaterialSpec = new MaterialSpec { MaterialSpecId = 9001, MaterialFamily = "Steel", DisplayName = "A36 1/4in", ThicknessIn = 0.25m, IsActive = true },
                InventoryLocation = new InventoryLocation { InventoryLocationId = 9001, LocationCode = "S-1", DisplayName = "Shelf 1", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true },
                ItemKind = InventoryItemKind.FullSheetBundle,
                Status = InventoryItemStatus.Available,
                QuantityOnHand = 20,
                ShapeClassification = ShapeClassification.Rectangular,
                LastObservedAtUtc = DateTime.UtcNow,
                LastObservedByUser = user
            };
            foreach (var hold in holds)
            {
                hold.InventoryItem = item;
                hold.CreatedByUser = user;
            }
            db.MaterialReservations.AddRange(holds);
            await db.SaveChangesAsync();
        }
    }

    private sealed class TestAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string TestScheme = "WorkboardTest";
        public const string RoleHeader = "X-Test-Role";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers[RoleHeader].ToString();
            if (string.IsNullOrWhiteSpace(role))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "7001"), new Claim(ClaimTypes.Name, "test-user"), new Claim(ClaimTypes.Role, role)],
                TestScheme);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), TestScheme)));
        }
    }
}
