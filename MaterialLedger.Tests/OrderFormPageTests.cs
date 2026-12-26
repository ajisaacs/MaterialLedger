using System.Net;
using MaterialLedger.Data.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

/// <summary>The order form as a browser posts it, on real SQL Server.</summary>
[Trait("Category", "Integration")]
public sealed class OrderFormPageTests(SqlServerTestDatabaseFixture fixture) : IClassFixture<SqlServerTestDatabaseFixture>
{
    private const string Url = "/PurchaseOrders/Create";
    private const string FormClass = "purchase-order-form";

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(20)]
    public async Task Form_starts_with_one_line_and_saves_every_line_added(int count)
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var form = new RenderedForm(await client.GetStringAsync(Url), FormClass);
        Assert.True(form.Has("Lines[0].QuantityOrdered"));
        Assert.Equal("", form["Lines[0].QuantityOrdered"]);
        Assert.False(form.Has("Lines[1].QuantityOrdered"));
        var number = Fill(form, seed, count);

        var response = await form.PostAsync(client, Url);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var order = await db.PurchaseOrders.Include(x => x.Lines).SingleAsync(x => x.PurchaseOrderNumber == number);
        Assert.Equal(Enumerable.Range(1, count).Select(x => (x, (decimal)x)), order.Lines.OrderBy(x => x.LineNumber).Select(x => (x.LineNumber, x.QuantityOrdered)));
    }

    [Fact]
    public async Task More_than_twenty_lines_are_refused_and_nothing_is_saved()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var form = new RenderedForm(await client.GetStringAsync(Url), FormClass);
        var number = Fill(form, seed, 21);
        form["NewVendorName"] = $"New-{number}";

        var page = await (await form.PostAsync(client, Url)).Content.ReadAsStringAsync();

        Assert.Contains("An order can have up to 20 lines.", page);
        Assert.False(await db.PurchaseOrders.AnyAsync(x => x.PurchaseOrderNumber == number));
        Assert.False(await db.Vendors.AnyAsync(x => x.Name == $"New-{number}"));
    }

    [Theory]
    [InlineData("Lines[1].QuantityOrdered", "lots", "Line 2: Quantity must be a number.")]
    [InlineData("Lines[1].QuantityOrdered", "", "Line 2: Quantity must be a whole number of at least 1.")]
    [InlineData("Lines[1].ExistingMaterialSpecId", "", "Line 2: Choose a material and thickness.")]
    [InlineData("Lines[1].UnitPrice", "cheap", "Line 2: Unit price must be a number.")]
    [InlineData("Lines[1].QuotedDeliveryDate", "soon", "Line 2: Quoted delivery date must be a date.")]
    [InlineData("PurchaseOrderNumber", "", "Enter the PO number.")]
    public async Task Mistake_names_its_line_and_keeps_every_line_and_the_submission_id(string field, string value, string message)
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var form = new RenderedForm(await client.GetStringAsync(Url), FormClass);
        var number = Fill(form, seed, 3);
        form["Lines[2].VendorDescription"] = "hot rolled";
        var good = form[field];
        form[field] = value;

        var page = await (await form.PostAsync(client, Url)).Content.ReadAsStringAsync();

        Assert.Contains(message, page);
        var again = new RenderedForm(page, FormClass);
        Assert.Equal(form["CorrelationId"], again["CorrelationId"]);
        Assert.Equal("3", again["Lines[2].QuantityOrdered"]);
        Assert.Equal("hot rolled", again["Lines[2].VendorDescription"]);
        Assert.False(again.Has("Lines[3].QuantityOrdered"));

        again[field] = good;
        Assert.Equal(HttpStatusCode.Redirect, (await again.PostAsync(client, Url)).StatusCode);
        Assert.Equal(3, await db.PurchaseOrderLines.CountAsync(x => x.PurchaseOrder!.PurchaseOrderNumber == number));
    }

    [Fact]
    public async Task Blank_line_is_ignored_but_an_order_of_only_blank_lines_is_refused()
    {
        await using var db = fixture.CreateContext();
        var seed = await ReceivingSeed.CreateAsync(db);
        await using var app = new SqlHostedPages(fixture);
        using var client = app.CreateClientFor(seed.UserId);
        var form = new RenderedForm(await client.GetStringAsync(Url), FormClass);
        var number = Fill(form, seed, 0);

        var page = await (await form.PostAsync(client, Url)).Content.ReadAsStringAsync();
        Assert.Contains("Choose a material and enter a quantity on at least one line.", page);

        form["Lines[1].ExistingMaterialSpecId"] = seed.SpecId.ToString();
        form["Lines[1].QuantityOrdered"] = "7";
        Assert.Equal(HttpStatusCode.Redirect, (await form.PostAsync(client, Url)).StatusCode);
        var line = await db.PurchaseOrderLines.SingleAsync(x => x.PurchaseOrder!.PurchaseOrderNumber == number);
        Assert.Equal((1, 7m), (line.LineNumber, line.QuantityOrdered));
    }

    private static string Fill(RenderedForm form, ReceivingSeed seed, int lineCount)
    {
        var number = $"PO-{Guid.NewGuid():N}"[..20];
        form["VendorId"] = seed.Vendor.VendorId.ToString();
        form["PurchaseOrderNumber"] = number;
        for (var i = 0; i < lineCount; i++)
        {
            form[$"Lines[{i}].ExistingMaterialSpecId"] = seed.SpecId.ToString();
            form[$"Lines[{i}].QuantityOrdered"] = (i + 1).ToString();
        }
        return number;
    }
}
