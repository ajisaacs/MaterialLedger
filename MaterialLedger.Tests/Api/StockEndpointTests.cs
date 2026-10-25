using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MaterialLedger.Data;
using MaterialLedger.Data.Models;
using MaterialLedger.Web.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MaterialLedger.Tests.Api;

/// <summary>The API-key routes the OpenNest desktop calls: <c>/api/stock/opennest</c> and <c>/api/stock/holds</c>.</summary>
public class StockEndpointTests : IClassFixture<StockEndpointTests.ApiFactory>
{
    private const string OpenNestKey = "opennest-test-key";
    private readonly ApiFactory factory;

    public StockEndpointTests(ApiFactory factory) => this.factory = factory;

    [Theory]
    [InlineData("/api/stock/opennest?material=Steel&grade=A36&thicknessIn=0.25")]
    [InlineData("/api/stock/holds?openNestNestId=4f7c2a1e-0b9d-4e55-8a6f-1c2d3e4f5a6b")]
    public async Task Routes_need_an_api_key(string path)
    {
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);

        using var wrongKey = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        wrongKey.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, "not-the-key");
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrongKey.GetAsync(path)).StatusCode);
    }

    [Theory]
    [InlineData("/api/stock/opennest?grade=A36&thicknessIn=0.25", "material")]
    [InlineData("/api/stock/opennest?material=%20&grade=A36&thicknessIn=0.25", "material")]
    [InlineData("/api/stock/opennest?material=Steel&grade=A36", "thicknessIn")]
    [InlineData("/api/stock/opennest?material=Steel&grade=A36&thicknessIn=0", "thicknessIn")]
    [InlineData("/api/stock/opennest?material=Steel&grade=A36&thicknessIn=-0.25", "thicknessIn")]
    [InlineData("/api/stock/opennest?material=Steel&grade=A36&thicknessIn=quarter", "thicknessIn")]
    [InlineData("/api/stock/holds", "openNestNestId")]
    [InlineData("/api/stock/holds?openNestNestId=nest-7", "openNestNestId")]
    [InlineData("/api/stock/holds?openNestNestId=00000000-0000-0000-0000-000000000000", "openNestNestId")]
    public async Task Bad_input_is_a_400_naming_the_parameter(string path, string parameter)
    {
        using var client = CreateKeyClient();

        var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.StartsWith(parameter, body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Unmapped_material_returns_mapped_false_with_empty_lists()
    {
        using var client = CreateKeyClient();

        var response = await client.GetAsync($"/api/stock/opennest?material=Unobtainium-{Guid.NewGuid():N}&grade=&thicknessIn=1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("mapped").GetBoolean());
        Assert.Equal(0, body.GetProperty("specs").GetArrayLength());
        Assert.Equal(0, body.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Mapped_material_matches_whatever_the_case_and_spacing_and_leaves_out_held_units()
    {
        var seed = await SeedStockAsync();
        using var client = CreateKeyClient();

        // Mapped as "{material}|a36|0.25"; OpenNest may send any case, extra spaces and trailing zeros.
        var response = await client.GetAsync(
            $"/api/stock/opennest?material={Uri.EscapeDataString($"  {seed.Material.ToUpperInvariant().Replace(" ", "   ")} ")}&grade={Uri.EscapeDataString(" a36 ")}&thicknessIn=0.2500");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("mapped").GetBoolean());
        var spec = Assert.Single(body.GetProperty("specs").EnumerateArray());
        Assert.Equal(seed.SpecId, spec.GetProperty("materialSpecId").GetInt64());

        var items = body.GetProperty("items").EnumerateArray().ToList();
        var bundle = Assert.Single(items, i => i.GetProperty("itemCode").GetString() == seed.BundleCode);
        Assert.Equal(2, bundle.GetProperty("quantity").GetInt32()); // 3 on hand, 1 held
        Assert.Equal("FullSheetBundle", bundle.GetProperty("kind").GetString());
        Assert.Equal(60m, bundle.GetProperty("widthIn").GetDecimal());
        Assert.Equal(120m, bundle.GetProperty("lengthIn").GetDecimal());
        Assert.Equal(seed.SpecId, bundle.GetProperty("materialSpecId").GetInt64());
        Assert.DoesNotContain(items, i => i.GetProperty("itemCode").GetString() == seed.HeldDropCode);
        Assert.Single(items);
    }

    [Fact]
    public async Task Proposed_mapping_is_not_used()
    {
        var material = $"Proposed {Guid.NewGuid():N}"[..20];
        await SeedAsync(db =>
        {
            var spec = new MaterialSpec { MaterialFamily = material, Grade = "A36", ThicknessIn = .25m, DisplayName = material, IsActive = true };
            db.MaterialSpecs.Add(spec);
            db.SaveChanges();
            db.MaterialSpecExternalMappings.Add(new MaterialSpecExternalMapping
            {
                ExternalSystem = "OpenNest", ExternalKey = $"{material.ToLowerInvariant()}|a36|0.25",
                MaterialSpecId = spec.MaterialSpecId, Status = ExternalMappingStatus.Proposed
            });
        });
        using var client = CreateKeyClient();

        var body = await client.GetFromJsonAsync<JsonElement>(
            $"/api/stock/opennest?material={Uri.EscapeDataString(material)}&grade=A36&thicknessIn=0.25");

        Assert.False(body.GetProperty("mapped").GetBoolean());
    }

    [Fact]
    public async Task Holds_lists_every_status_for_the_nest_oldest_first_and_no_other_nest()
    {
        var nestId = Guid.NewGuid();
        var otherNestId = Guid.NewGuid();
        var created = new DateTime(2026, 10, 20, 14, 0, 0, DateTimeKind.Utc);
        var codes = new List<string>();
        long newestId = 0, oldestId = 0;
        await SeedAsync(db =>
        {
            var (user, slot, spec) = Basics(db);
            var drop = Item(spec, slot, user, InventoryItemKind.Drop, 1m, 52.5m, 30m); // long side first
            var sheet = Item(spec, slot, user, InventoryItemKind.FullSheet, 1m, 48m, 96m);
            var other = Item(spec, slot, user, InventoryItemKind.FullSheet, 1m, 48m, 96m);
            db.InventoryItems.AddRange(drop, sheet, other);
            db.SaveChanges();
            codes.AddRange([drop.PublicItemCode, sheet.PublicItemCode]);
            var newest = Hold(sheet, user, nestId, ReservationStatus.ClosedConsumed, created.AddHours(1));
            var oldest = Hold(drop, user, nestId, ReservationStatus.Approved, created);
            db.MaterialReservations.AddRange(newest, oldest, Hold(other, user, otherNestId, ReservationStatus.Approved, created));
            db.SaveChanges();
            (newestId, oldestId) = (newest.MaterialReservationId, oldest.MaterialReservationId);
        });
        using var client = CreateKeyClient();

        var response = await client.GetAsync($"/api/stock/holds?openNestNestId={nestId:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(nestId, body.GetProperty("openNestNestId").GetGuid());
        var holds = body.GetProperty("holds").EnumerateArray().ToList();
        Assert.Equal(2, holds.Count);

        var first = holds[0];
        Assert.Equal(oldestId, first.GetProperty("materialReservationId").GetInt64());
        Assert.Equal(codes[0], first.GetProperty("itemCode").GetString());
        Assert.Equal(30m, first.GetProperty("widthIn").GetDecimal());
        Assert.Equal(52.5m, first.GetProperty("lengthIn").GetDecimal());
        Assert.Equal("Approved", first.GetProperty("status").GetString());
        Assert.Equal("SLOT-STOCK", first.GetProperty("locationCode").GetString());
        Assert.Equal("2026-10-20T14:00:00Z", first.GetProperty("createdAtUtc").GetString());

        Assert.Equal(newestId, holds[1].GetProperty("materialReservationId").GetInt64());
        Assert.Equal(codes[1], holds[1].GetProperty("itemCode").GetString());
        Assert.Equal("ClosedConsumed", holds[1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Holds_for_a_nest_without_any_is_an_empty_list()
    {
        using var client = CreateKeyClient();
        var nestId = Guid.NewGuid();

        var response = await client.GetAsync($"/api/stock/holds?openNestNestId={nestId:N}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(nestId, body.GetProperty("openNestNestId").GetGuid());
        Assert.Equal(0, body.GetProperty("holds").GetArrayLength());
    }

    private sealed record StockSeed(string Material, long SpecId, string BundleCode, string HeldDropCode);

    private async Task<StockSeed> SeedStockAsync()
    {
        var material = $"Mild Steel {Guid.NewGuid():N}"[..24];
        StockSeed? seed = null;
        await SeedAsync(db =>
        {
            var (user, slot, spec) = Basics(db);
            spec.MaterialFamily = material;
            var unmapped = new MaterialSpec { MaterialFamily = material, Grade = "A36", Finish = "PO", ThicknessIn = .25m, DisplayName = "Other", IsActive = true };
            db.MaterialSpecs.Add(unmapped);
            db.SaveChanges();
            db.MaterialSpecExternalMappings.Add(new MaterialSpecExternalMapping
            {
                ExternalSystem = "OpenNest",
                ExternalKey = MaterialLedger.Data.Materials.OpenNestMaterialKey.For(material, "A36", .25m),
                MaterialSpecId = spec.MaterialSpecId,
                Status = ExternalMappingStatus.Approved,
            });
            var bundle = Item(spec, slot, user, InventoryItemKind.FullSheetBundle, 3m, 60m, 120m);
            var heldDrop = Item(spec, slot, user, InventoryItemKind.Drop, 1m, 20m, 30m);
            var otherSpec = Item(unmapped, slot, user, InventoryItemKind.FullSheet, 1m, 48m, 96m);
            db.InventoryItems.AddRange(bundle, heldDrop, otherSpec);
            db.SaveChanges();
            db.MaterialReservations.AddRange(
                Hold(bundle, user, null, ReservationStatus.Approved, DateTime.UtcNow),
                Hold(heldDrop, user, null, ReservationStatus.Proposed, DateTime.UtcNow));
            seed = new StockSeed(material, spec.MaterialSpecId, bundle.PublicItemCode, heldDrop.PublicItemCode);
        });
        return seed!;
    }

    private static (AppUser User, InventoryLocation Slot, MaterialSpec Spec) Basics(MaterialLedgerDbContext db)
    {
        var user = new AppUser { Username = $"t_{Guid.NewGuid():N}", DisplayName = "T", Role = AppUserRole.Programmer, IsActive = true, PasswordHash = "x" };
        var slot = new InventoryLocation { LocationCode = "SLOT-STOCK", DisplayName = "Shelf", LocationType = InventoryLocationType.Shelf, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true };
        var spec = new MaterialSpec { MaterialFamily = $"Fam-{Guid.NewGuid():N}"[..20], Grade = "A36", ThicknessIn = .25m, DisplayName = "A36 1/4", IsActive = true };
        db.AddRange(user, slot, spec);
        db.SaveChanges();
        return (user, slot, spec);
    }

    private static InventoryItem Item(MaterialSpec spec, InventoryLocation slot, AppUser user, InventoryItemKind kind, decimal qty, decimal width, decimal length) => new()
    {
        PublicItemCode = $"IT-{Guid.NewGuid():N}"[..20],
        MaterialSpecId = spec.MaterialSpecId,
        InventoryLocationId = slot.InventoryLocationId,
        ItemKind = kind,
        Status = InventoryItemStatus.Available,
        QuantityOnHand = qty,
        UsableWidthIn = width,
        UsableLengthIn = length,
        ShapeClassification = ShapeClassification.Rectangular,
        LastObservedAtUtc = DateTime.UtcNow,
        LastObservedBy = user.AppUserId,
    };

    private static MaterialReservation Hold(InventoryItem item, AppUser user, Guid? nestId, ReservationStatus status, DateTime createdAtUtc) => new()
    {
        InventoryItemId = item.InventoryItemId,
        OpenNestNestId = nestId,
        NestName = nestId is null ? null : "Nest",
        Status = status,
        ReservedQuantity = 1,
        CreatedAtUtc = createdAtUtc,
        CreatedBy = user.AppUserId,
    };

    private async Task SeedAsync(Action<MaterialLedgerDbContext> seed)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MaterialLedgerDbContext>();
        seed(db);
        await db.SaveChangesAsync();
    }

    private HttpClient CreateKeyClient()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, OpenNestKey);
        return client;
    }

    public sealed class ApiFactory : WebApplicationFactory<Program>
    {
        private readonly string databaseName = $"stock-endpoint-tests-{Guid.NewGuid()}";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Api:Keys:OpenNest"] = OpenNestKey }));
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<MaterialLedgerDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<MaterialLedgerDbContext>>();
                services.RemoveAll<MaterialLedgerDbContext>();
                services.AddDbContext<MaterialLedgerDbContext>(options => options.UseInMemoryDatabase(databaseName));
            });
        }
    }
}
