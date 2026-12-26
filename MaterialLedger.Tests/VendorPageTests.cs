using System.Net;
using MaterialLedger.Data.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

/// <summary>The vendor pages as a browser sees and posts them, on real SQL Server.</summary>
[Trait("Category", "Integration")]
public sealed class VendorPageTests(SqlServerTestDatabaseFixture fixture) : IClassFixture<SqlServerTestDatabaseFixture>
{
    private const string ListUrl = "/Vendors";
    private const string OpenOnLoad = "DOMContentLoaded";

    [Theory]
    [InlineData("Programmer")]
    [InlineData("Manager")]
    public async Task Saving_the_dialog_adds_the_vendor_and_returns_to_the_list_with_a_confirmation(string role)
    {
        var userId = await SeedUserAsync();
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(userId, role);
        var html = await client.GetStringAsync(ListUrl);
        Assert.Contains("onclick=\"openAddVendor()\">Add vendor</button>", html);
        Assert.DoesNotContain(OpenOnLoad, html);
        var name = $"Vendor {Guid.NewGuid():N}";
        var form = Fill(html, name);

        var response = await form.PostAsync(client, ListUrl);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(ListUrl, response.Headers.Location?.ToString());
        var list = WebUtility.HtmlDecode(await client.GetStringAsync(ListUrl));
        Assert.Contains($"role=\"status\">Added {name}.</p>", list);
        Assert.Contains($">{name}</a>", list);
        Assert.DoesNotContain(OpenOnLoad, list);
        Assert.DoesNotContain("role=\"status\"", await client.GetStringAsync(ListUrl));
        var vendor = await FindAsync(name);
        Assert.Equal("Pat Jones", vendor!.ContactName);
        Assert.Equal("pat@example.com", vendor.ContactEmail);
        Assert.Equal("555-0100", vendor.ContactPhone);
        Assert.Equal("Call first", vendor.Notes);
    }

    [Fact]
    public async Task Operators_see_no_add_button_and_a_real_post_is_refused()
    {
        var userId = await SeedUserAsync();
        await using var app = new SqlHostedPages(fixture);
        using var programmer = app.CreateClientFor(userId);
        using var client = app.CreateClientFor(userId, "Operator");
        var html = await client.GetStringAsync(ListUrl);
        Assert.DoesNotContain("Add vendor", html);
        Assert.DoesNotContain("<dialog", html);
        var name = $"Vendor {Guid.NewGuid():N}";
        var form = Fill(await programmer.GetStringAsync(ListUrl), name);
        // The token on the operator's own page belongs to the operator, so only the role can refuse this.
        form["__RequestVerificationToken"] = new RenderedForm(html.Replace("action=\"/Logout\"", "class=\"signout-form\""), "signout-form")["__RequestVerificationToken"];

        var response = await form.PostAsync(client, ListUrl);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(await FindAsync(name));
    }

    [Fact]
    public async Task Post_without_the_antiforgery_token_is_refused()
    {
        var userId = await SeedUserAsync();
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(userId);
        var name = $"Vendor {Guid.NewGuid():N}";
        var form = Fill(await client.GetStringAsync(ListUrl), name);
        form["__RequestVerificationToken"] = null;

        Assert.Equal(HttpStatusCode.BadRequest, (await form.PostAsync(client, ListUrl)).StatusCode);
        Assert.Null(await FindAsync(name));
    }

    [Theory]
    [InlineData("   ", "Vendor name is required.")]
    [InlineData("", "Vendor name is required.")]
    [InlineData("duplicate", "already exists.")]
    [InlineData("too long", "Vendor name cannot exceed 200 characters.")]
    public async Task A_refused_vendor_reopens_the_dialog_with_the_message_and_everything_typed(string typed, string message)
    {
        var userId = await SeedUserAsync();
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(userId);
        var html = await client.GetStringAsync(ListUrl);
        if (typed == "duplicate")
        {
            typed = $"Vendor {Guid.NewGuid():N}";
            await Fill(html, typed).PostAsync(client, ListUrl);
            await client.GetStringAsync(ListUrl);
        }
        else if (typed == "too long") typed = new string('x', 201);

        var response = await Fill(html, typed).PostAsync(client, ListUrl);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains(OpenOnLoad, page);
        var dialog = WebUtility.HtmlDecode(page[page.IndexOf("<dialog", StringComparison.Ordinal)..page.IndexOf("</dialog>", StringComparison.Ordinal)]);
        Assert.Matches($"role=\"alert\">[^<]*{message}</p>", dialog);
        var again = new RenderedForm(page, "add-vendor-form");
        Assert.Equal(typed, again["Input.Name"]);
        Assert.Equal("Pat Jones", again["Input.ContactName"]);
        Assert.Equal("pat@example.com", again["Input.ContactEmail"]);
        Assert.Equal("555-0100", again["Input.ContactPhone"]);
        Assert.Equal("Call first", again["Input.Notes"]);
        Assert.Contains("<th>Vendor</th>", page);
    }

    [Fact]
    public async Task Old_add_page_address_goes_to_the_list()
    {
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(1);

        var response = await client.GetAsync("/Vendors/Create");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(ListUrl, response.Headers.Location?.ToString());
    }

    private static RenderedForm Fill(string html, string name) => new(html, "add-vendor-form")
    {
        ["Input.Name"] = name, ["Input.ContactName"] = "Pat Jones", ["Input.ContactEmail"] = "pat@example.com",
        ["Input.ContactPhone"] = "555-0100", ["Input.Notes"] = "Call first"
    };

    private async Task<int> SeedUserAsync()
    {
        await using var db = fixture.CreateContext();
        return (await ReceivingSeed.CreateAsync(db)).UserId;
    }

    private async Task<Vendor?> FindAsync(string name)
    {
        await using var db = fixture.CreateContext();
        return await db.Vendors.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name);
    }
}
