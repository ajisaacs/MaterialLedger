using System.Net;
using System.Text.RegularExpressions;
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
        Assert.Equal("Call first", vendor!.Notes);
        var contact = Assert.Single(vendor.Contacts);
        Assert.Equal(("Pat Jones", "Sales", "pat@example.com", "555-0100"), (contact.Name, contact.Role, contact.Email, contact.Phone));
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
        form["__RequestVerificationToken"] = Token(html);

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
        Assert.Equal("Pat Jones", again["Contact.Name"]);
        Assert.Equal("Sales", again["Contact.Role"]);
        Assert.Equal("pat@example.com", again["Contact.Email"]);
        Assert.Equal("555-0100", again["Contact.Phone"]);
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

    [Fact]
    public async Task List_shows_the_first_contact_and_how_many_more_there_are()
    {
        var named = await AddVendorAsync(new() { Name = "Pat Jones", Email = "pat@example.com" }, new() { Name = "Sam" }, new() { Phone = "555-0103" });
        var email = await AddVendorAsync(new VendorContact { Email = "both@example.com", Phone = "555-0101" });
        var phone = await AddVendorAsync(new() { Role = "Shipping", Phone = "555-0102" }, new() { Name = "Kim" });
        var none = await AddVendorAsync();
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(1, "Operator");

        var page = WebUtility.HtmlDecode(await client.GetStringAsync(ListUrl));

        Assert.Contains($"{named.Name}</a></td><td>Pat Jones +2 more</td>", page);
        Assert.Contains($"{email.Name}</a></td><td>both@example.com</td>", page);
        Assert.Contains($"{phone.Name}</a></td><td>555-0102 +1 more</td>", page);
        Assert.Contains($"{none.Name}</a></td><td>—</td>", page);
    }

    [Fact]
    public async Task Contacts_are_added_changed_and_removed_on_the_vendor_page()
    {
        var userId = await SeedUserAsync();
        var vendor = await AddVendorAsync(new VendorContact { Name = "Pat Jones", Role = "Sales" });
        var url = DetailsUrl(vendor);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(userId);

        var form = ContactForm(await client.GetStringAsync(url), null, "Sam O'Neil", "sam@example.com");
        var added = await form.PostAsync(client, $"{url}?handler=SaveContact");
        await form.PostAsync(client, $"{url}?handler=SaveContact");

        Assert.Equal(HttpStatusCode.Redirect, added.StatusCode);
        Assert.Equal(url, added.Headers.Location?.ToString());
        var page = WebUtility.HtmlDecode(await client.GetStringAsync(url));
        Assert.Contains("role=\"status\">Contact added.</p>", page);
        Assert.Contains("Sam O'Neil", page);
        Assert.Contains("sam@example.com", page);
        var contacts = (await FindAsync(vendor.Name))!.Contacts;
        Assert.Equal(["Pat Jones", "Sam O'Neil"], contacts.Select(x => x.Name));

        var changed = await ContactForm(page, contacts[0].VendorContactId, "Pat Smith", null).PostAsync(client, $"{url}?handler=SaveContact");
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        page = await client.GetStringAsync(url);
        Assert.Contains("role=\"status\">Contact saved.</p>", page);
        contacts = (await FindAsync(vendor.Name))!.Contacts;
        Assert.Equal(["Pat Smith", "Sam O'Neil"], contacts.Select(x => x.Name));

        var remove = new RenderedForm(page, "vendor-contact-remove");
        Assert.Equal(contacts[0].VendorContactId.ToString(), remove["ContactId"]);
        Assert.Contains("data-confirm=\"Remove Pat Smith from this vendor?\" onsubmit=\"return confirm(this.dataset.confirm)\"", page);
        var removed = await remove.PostAsync(client, $"{url}?handler=RemoveContact");
        Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
        Assert.Contains("role=\"status\">Contact removed.</p>", await client.GetStringAsync(url));
        Assert.Equal("Sam O'Neil", Assert.Single((await FindAsync(vendor.Name))!.Contacts).Name);
    }

    [Theory]
    [InlineData(false, "Add contact")]
    [InlineData(true, "Edit contact")]
    public async Task A_refused_contact_reopens_its_dialog_with_the_message_and_everything_typed(bool editing, string title)
    {
        var userId = await SeedUserAsync();
        var vendor = await AddVendorAsync(new() { Name = "Pat Jones" }, new() { Name = "Sam" });
        var url = DetailsUrl(vendor);
        long? contactId = editing ? vendor.Contacts[0].VendorContactId : null;
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(userId);

        var response = await ContactForm(await client.GetStringAsync(url), contactId, " ", null).PostAsync(client, $"{url}?handler=SaveContact");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains(OpenOnLoad, page);
        Assert.Contains($"<h2 id=\"contact-title\">{title}</h2>", page);
        Assert.Contains("role=\"alert\">Enter a name, email or phone for the contact.</p>", page);
        var again = new RenderedForm(page, "contact-form");
        Assert.Equal(contactId?.ToString() ?? "", again["ContactId"]);
        Assert.Equal("Shipping", again["Contact.Role"]);
        // The other contacts' remove buttons must still name their own contact.
        foreach (var contact in vendor.Contacts)
            Assert.Contains($"name=\"ContactId\" value=\"{contact.VendorContactId}\"", page[page.IndexOf("vendor-contact-list", StringComparison.Ordinal)..page.IndexOf("<dialog", StringComparison.Ordinal)]);
        Assert.Equal(["Pat Jones", "Sam"], (await FindAsync(vendor.Name))!.Contacts.Select(x => x.Name));
    }

    [Fact]
    public async Task Operators_see_contacts_but_every_contact_post_is_refused()
    {
        var userId = await SeedUserAsync();
        var vendor = await AddVendorAsync(new VendorContact { Name = "Pat Jones", Phone = "555-0100" });
        var contactId = vendor.Contacts[0].VendorContactId;
        var url = DetailsUrl(vendor);
        await using var app = new SqlHostedPages(fixture);
        using var programmer = app.CreateClientFor(userId);
        using var client = app.CreateClientFor(userId, "Operator");
        var html = await client.GetStringAsync(url);
        Assert.Contains("Pat Jones", html);
        Assert.Contains("555-0100", html);
        Assert.DoesNotContain("<dialog", html);
        Assert.DoesNotContain("handler=RemoveContact", html);
        Assert.DoesNotContain("Add contact", html);
        var full = await programmer.GetStringAsync(url);

        foreach (var (form, handler) in new[]
                 {
                     (ContactForm(full, null, "New", null), "SaveContact"),
                     (ContactForm(full, contactId, "Changed", null), "SaveContact"),
                     (new RenderedForm(full, "vendor-contact-remove"), "RemoveContact")
                 })
        {
            form["__RequestVerificationToken"] = Token(html);
            Assert.Equal(HttpStatusCode.Forbidden, (await form.PostAsync(client, $"{url}?handler={handler}")).StatusCode);
        }

        Assert.Equal("Pat Jones", Assert.Single((await FindAsync(vendor.Name))!.Contacts).Name);
    }

    [Fact]
    public async Task Operators_cannot_add_a_vendor_part()
    {
        var userId = await SeedUserAsync();
        var vendor = await AddVendorAsync();
        var url = DetailsUrl(vendor);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(userId, "Operator");
        // An operator's vendor page has no form, so the token comes from the menu's sign-out form.
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(await client.GetStringAsync(url))!,
            ["NewPart.PartNumber"] = "P-1"
        });

        var response = await client.PostAsync($"{url}?handler=AddPart", content);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = fixture.CreateContext();
        Assert.False(await db.VendorParts.AnyAsync(x => x.VendorId == vendor.VendorId));
    }

    [Fact]
    public async Task Another_vendors_contact_cannot_be_changed_or_removed()
    {
        var userId = await SeedUserAsync();
        var mine = await AddVendorAsync(new VendorContact { Name = "Mine" });
        var other = await AddVendorAsync(new VendorContact { Name = "Other" });
        var otherId = other.Contacts[0].VendorContactId;
        var url = DetailsUrl(mine);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(userId);
        var html = await client.GetStringAsync(url);

        // The second round also posts the other vendor's id, which must not win over the one in the address.
        foreach (var postedVendorId in new[] { null, other.VendorId.ToString() })
        {
            var save = ContactForm(html, otherId, "Taken", null);
            var remove = new RenderedForm(html, "vendor-contact-remove") { ["ContactId"] = otherId.ToString() };
            save["Id"] = remove["Id"] = postedVendorId;
            foreach (var response in new[] { await save.PostAsync(client, $"{url}?handler=SaveContact"), await remove.PostAsync(client, $"{url}?handler=RemoveContact") })
            {
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                Assert.Contains("This contact is no longer on this vendor.", await response.Content.ReadAsStringAsync());
            }
        }

        Assert.Equal("Other", Assert.Single((await FindAsync(other.Name))!.Contacts).Name);
        Assert.Equal("Mine", Assert.Single((await FindAsync(mine.Name))!.Contacts).Name);
        Assert.Equal(HttpStatusCode.NotFound, (await ContactForm(html, null, "Nobody", null).PostAsync(client, "/Vendors/Details/999999?handler=SaveContact")).StatusCode);
    }

    [Fact]
    public async Task Edit_page_has_no_contact_fields_and_saving_it_changes_no_contact()
    {
        var userId = await SeedUserAsync();
        var vendor = await AddVendorAsync(new VendorContact { Name = "Pat Jones" });
        var url = $"/Vendors/Edit/{vendor.VendorId}";
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(userId);
        var html = await client.GetStringAsync(url);
        Assert.DoesNotContain("Contact name", html);
        Assert.DoesNotContain("Email", html);
        Assert.DoesNotContain("Phone", html);

        var response = await client.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(html), ["Input.Name"] = vendor.Name, ["Input.Notes"] = "Closed Fridays", ["IsActive"] = "true"
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var saved = await FindAsync(vendor.Name);
        Assert.Equal("Closed Fridays", saved!.Notes);
        Assert.Equal("Old name", saved.ContactName);
        Assert.Equal("Pat Jones", Assert.Single(saved.Contacts).Name);
    }

    private static string DetailsUrl(Vendor vendor) => $"/Vendors/Details/{vendor.VendorId}";

    private static string Token(string html) =>
        Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

    private static RenderedForm ContactForm(string html, long? contactId, string? name, string? email) => new(html, "contact-form")
    {
        ["ContactId"] = contactId?.ToString() ?? "", ["Contact.Name"] = name, ["Contact.Role"] = "Shipping", ["Contact.Email"] = email
    };

    private async Task<Vendor> AddVendorAsync(params VendorContact[] contacts)
    {
        foreach (var contact in contacts) contact.CreatedAtUtc = DateTime.UtcNow;
        await using var db = fixture.CreateContext();
        var vendor = new Vendor { Name = $"Vendor {Guid.NewGuid():N}", ContactName = "Old name", IsActive = true, CreatedAtUtc = DateTime.UtcNow };
        db.Vendors.Add(vendor);
        await db.SaveChangesAsync();
        // One at a time, so the ids follow the order given.
        foreach (var contact in contacts)
        {
            vendor.Contacts.Add(contact);
            await db.SaveChangesAsync();
        }
        return vendor;
    }

    private static RenderedForm Fill(string html, string name) => new(html, "add-vendor-form")
    {
        ["Input.Name"] = name, ["Input.Notes"] = "Call first", ["Contact.Name"] = "Pat Jones", ["Contact.Role"] = "Sales",
        ["Contact.Email"] = "pat@example.com", ["Contact.Phone"] = "555-0100"
    };

    private async Task<int> SeedUserAsync()
    {
        await using var db = fixture.CreateContext();
        return (await ReceivingSeed.CreateAsync(db)).UserId;
    }

    private async Task<Vendor?> FindAsync(string name)
    {
        await using var db = fixture.CreateContext();
        return await db.Vendors.AsNoTracking().Include(x => x.Contacts.OrderBy(c => c.VendorContactId)).SingleOrDefaultAsync(x => x.Name == name);
    }
}
