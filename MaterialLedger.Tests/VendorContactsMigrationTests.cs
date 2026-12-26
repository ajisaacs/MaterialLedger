using MaterialLedger.Data;
using MaterialLedger.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace MaterialLedger.Tests;

/// <summary>AddVendorContacts run against vendors saved by the build before it.</summary>
[Trait("Category", "Integration")]
public sealed class VendorContactsMigrationTests(SqlServerTestDatabaseFixture fixture) : IClassFixture<SqlServerTestDatabaseFixture>
{
    private const string MigrationBefore = "20261025200008_AddOpenNestAcceptanceRules";

    [Fact]
    public async Task Migration_copies_each_vendors_contact_once_and_keeps_the_old_columns()
    {
        await using var db = fixture.CreateContext();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(MigrationBefore);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO material.Vendors (Name, ContactName, ContactEmail, ContactPhone, IsActive, CreatedAtUtc) VALUES
                (N'All', N'Pat Jones', N'pat@example.com', N'555-0100', 1, SYSUTCDATETIME()),
                (N'Name only', N'Sam', NULL, NULL, 1, SYSUTCDATETIME()),
                (N'Email only', NULL, N'sales@example.com', N'  ', 0, SYSUTCDATETIME()),
                (N'Phone only', N'', NULL, N' 555-0199 ', 1, SYSUTCDATETIME()),
                (N'None', NULL, NULL, NULL, 1, SYSUTCDATETIME()),
                (N'Blank', N'', N' ', N'   ', 1, SYSUTCDATETIME());
            """);
        var before = await OldColumnsAsync(db);

        await migrator.MigrateAsync();
        await migrator.MigrateAsync();

        Assert.Equal(before, await OldColumnsAsync(db));
        var vendors = await db.Vendors.AsNoTracking().Include(x => x.Contacts).ToDictionaryAsync(x => x.Name);
        AssertContact(vendors["All"], "Pat Jones", "pat@example.com", "555-0100");
        AssertContact(vendors["Name only"], "Sam", null, null);
        AssertContact(vendors["Email only"], null, "sales@example.com", null);
        AssertContact(vendors["Phone only"], null, null, "555-0199");
        Assert.Empty(vendors["None"].Contacts);
        Assert.Empty(vendors["Blank"].Contacts);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    private static void AssertContact(Vendor vendor, string? name, string? email, string? phone)
    {
        var contact = Assert.Single(vendor.Contacts);
        Assert.Equal((name, null, email, phone), (contact.Name, contact.Role, contact.Email, contact.Phone));
    }

    private static Task<List<string>> OldColumnsAsync(MaterialLedgerDbContext db) => db.Database
        .SqlQueryRaw<string>("SELECT CONCAT(Name, '|', ISNULL(ContactName, '<null>'), '|', ISNULL(ContactEmail, '<null>'), '|', ISNULL(ContactPhone, '<null>')) AS Value FROM material.Vendors")
        .ToListAsync();
}
