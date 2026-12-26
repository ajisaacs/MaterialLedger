using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using MaterialLedger.Data;
using MaterialLedger.Data.Models;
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

namespace MaterialLedger.Tests;

/// <summary>The real app in-process on the throwaway SQL Server database, signed in as a chosen user and role.</summary>
internal sealed class SqlHostedPages(SqlServerTestDatabaseFixture fixture) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<MaterialLedgerDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<MaterialLedgerDbContext>>();
            services.RemoveAll<MaterialLedgerDbContext>();
            services.AddScoped(_ => fixture.CreateContext());
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestSignIn.SchemeName;
                options.DefaultChallengeScheme = TestSignIn.SchemeName;
                options.DefaultForbidScheme = TestSignIn.SchemeName;
            }).AddScheme<AuthenticationSchemeOptions, TestSignIn>(TestSignIn.SchemeName, _ => { });
        });
    }

    public HttpClient CreateClientFor(int userId, string role = "Programmer")
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-User", userId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        return client;
    }

    private sealed class TestSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "HostedPagesTest";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, Request.Headers["X-Test-User"].ToString()), new Claim(ClaimTypes.Name, "test-user"),
                    new Claim(ClaimTypes.Role, Request.Headers["X-Test-Role"].ToString())], SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}

/// <summary>The fields a browser would send for one form of a rendered page, without running its script.</summary>
internal sealed class RenderedForm
{
    private readonly List<KeyValuePair<string, string>> _fields = [];

    public RenderedForm(string html, string cssClass)
    {
        var form = Regex.Match(html, $"<form[^>]*class=\"{cssClass}\".*?</form>", RegexOptions.Singleline);
        if (!form.Success) throw new InvalidOperationException($"No form with class {cssClass}.");
        foreach (Match field in Regex.Matches(form.Value, "<input[^>]*>|<select.*?</select>|<textarea.*?</textarea>", RegexOptions.Singleline))
        {
            var tag = field.Value[..(field.Value.IndexOf('>') + 1)];
            if (Attribute(tag, "name") is not { } name) continue;
            if (tag.StartsWith("<select", StringComparison.Ordinal))
            {
                var chosen = Regex.Matches(field.Value, "<option[^>]*>").FirstOrDefault(x => x.Value.Contains("selected=\"selected\""));
                _fields.Add(new(name, chosen is null ? "" : Attribute(chosen.Value, "value") ?? ""));
            }
            else if (tag.StartsWith("<textarea", StringComparison.Ordinal))
                _fields.Add(new(name, WebUtility.HtmlDecode(Regex.Match(field.Value, ">(.*)</textarea>", RegexOptions.Singleline).Groups[1].Value).Trim()));
            else if (Attribute(tag, "type") != "checkbox" || tag.Contains("checked=\"checked\""))
                _fields.Add(new(name, Attribute(tag, "value") ?? ""));
        }
    }

    public string? this[string name]
    {
        get => _fields.Where(x => x.Key == name).Select(x => x.Value).FirstOrDefault();
        set
        {
            _fields.RemoveAll(x => x.Key == name);
            if (value is not null) _fields.Add(new(name, value));
        }
    }

    public bool Has(string name) => _fields.Any(x => x.Key == name);

    public async Task<HttpResponseMessage> PostAsync(HttpClient client, string url) =>
        await client.PostAsync(url, new FormUrlEncodedContent(_fields));

    private static string? Attribute(string tag, string name) =>
        Regex.Match(tag, $"\\s{name}=\"([^\"]*)\"") is { Success: true } match ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
}

/// <summary>A user, a material, a rack with two slots and a vendor, unique per call.</summary>
internal sealed record ReceivingSeed(int UserId, long SpecId, string RackName, InventoryLocation SlotA, InventoryLocation SlotB, Vendor Vendor)
{
    public static async Task<ReceivingSeed> CreateAsync(MaterialLedgerDbContext db)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var user = new AppUser { Username = $"t_{id}", DisplayName = "T", Role = AppUserRole.Programmer, IsActive = true, PasswordHash = "x" };
        var spec = new MaterialSpec { MaterialFamily = $"Plate-{id}", Grade = "A36", ThicknessIn = 0.25m, DisplayName = $"A36 {id}", IsActive = true };
        var vendor = new Vendor { Name = $"Acme-{id}", IsActive = true, CreatedAtUtc = DateTime.UtcNow };
        var rack = Location($"RACK-{id}", $"Rack {id}", InventoryLocationType.Rack);
        var slotA = Location($"A-{id}", "Slot A", InventoryLocationType.Shelf);
        var slotB = Location($"B-{id}", "Slot B", InventoryLocationType.Shelf);
        slotA.ParentInventoryLocation = rack;
        slotB.ParentInventoryLocation = rack;
        db.AddRange(user, spec, vendor, slotA, slotB);
        await db.SaveChangesAsync();
        return new ReceivingSeed(user.AppUserId, spec.MaterialSpecId, rack.DisplayName, slotA, slotB, vendor);
    }

    /// <summary>One order; every quantity becomes a line of 48 x 96 at 5.25 each.</summary>
    public async Task<PurchaseOrder> AddOrderAsync(MaterialLedgerDbContext db, params decimal[] quantities)
    {
        var order = new PurchaseOrder
        {
            VendorId = Vendor.VendorId, PurchaseOrderNumber = $"PO-{Guid.NewGuid():N}"[..20], CreatedAtUtc = DateTime.UtcNow, CreatedBy = UserId,
            Lines = quantities.Select((quantity, i) => new PurchaseOrderLine
            {
                LineNumber = i + 1, MaterialSpecId = SpecId, QuantityOrdered = quantity, UnitPrice = 5.25m,
                UsableWidthIn = 48m, UsableLengthIn = 96m, Status = PurchaseOrderLineStatus.Open
            }).ToList()
        };
        db.PurchaseOrders.Add(order);
        await db.SaveChangesAsync();
        return order;
    }

    private static InventoryLocation Location(string code, string name, InventoryLocationType type) => new()
    {
        LocationCode = code, DisplayName = name, LocationType = type, StorageMode = InventoryStorageMode.RolloutShelf, IsActive = true
    };
}
