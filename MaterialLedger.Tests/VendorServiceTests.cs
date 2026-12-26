using MaterialLedger.Data;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Vendors;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

[Trait("Category", "Integration")]
public class VendorServiceTests : IClassFixture<SqlServerTestDatabaseFixture>
{
    private readonly SqlServerTestDatabaseFixture _fixture;
    public VendorServiceTests(SqlServerTestDatabaseFixture fixture) => _fixture = fixture;

    private static async Task<int> SeedUserAsync(MaterialLedgerDbContext db)
    {
        var user = new AppUser
        {
            Username = $"vendor_test_{Guid.NewGuid():N}",
            PasswordHash = "unused",
            DisplayName = "Vendor Test User",
            Role = AppUserRole.Manager,
            IsActive = true
        };
        db.AppUsers.Add(user);
        await db.SaveChangesAsync();
        return user.AppUserId;
    }

    [Fact]
    public async Task CreateVendorAsync_RejectsBlankAndOverlengthNames()
    {
        await using var db = _fixture.CreateContext();
        var userId = await SeedUserAsync(db);
        var service = new VendorService(db, new OperationLogGuard(db));

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateVendorAsync(
            Guid.NewGuid(), new CreateVendorRequest("   ", null, null), userId));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateVendorAsync(
            Guid.NewGuid(), new CreateVendorRequest(new string('x', 201), null, null), userId));
    }

    [Fact]
    public async Task CreateVendorAndPartAsync_TrimValuesAndRejectNormalizedDuplicates()
    {
        await using var db = _fixture.CreateContext();
        var userId = await SeedUserAsync(db);
        var service = new VendorService(db, new OperationLogGuard(db));
        var vendorName = $"Acme Metals {Guid.NewGuid():N}";

        var vendor = await service.CreateVendorAsync(
            Guid.NewGuid(), new CreateVendorRequest($"  {vendorName}  ", null, null), userId);
        Assert.Equal(vendorName, vendor.Name);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateVendorAsync(
            Guid.NewGuid(), new CreateVendorRequest(vendorName.ToLowerInvariant(), null, null), userId));

        var part = await service.CreateVendorPartAsync(
            Guid.NewGuid(), new CreateVendorPartRequest(vendor.VendorId, "  A-100  ", null, null, null), userId);
        Assert.Equal("A-100", part.PartNumber);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateVendorPartAsync(
            Guid.NewGuid(), new CreateVendorPartRequest(vendor.VendorId, "a-100", null, null, null), userId));
    }

    [Fact]
    public async Task UpdateVendorAsync_DeactivatesInsteadOfDeleting()
    {
        await using var db = _fixture.CreateContext();
        var userId = await SeedUserAsync(db);
        var service = new VendorService(db, new OperationLogGuard(db));
        var vendorName = $"Acme Metals {Guid.NewGuid():N}";
        var vendor = await service.CreateVendorAsync(
            Guid.NewGuid(), new CreateVendorRequest(vendorName, null, null), userId);

        var updated = await service.UpdateVendorAsync(vendor.VendorId,
            new UpdateVendorRequest(vendorName, null, false), userId);

        Assert.False(updated.IsActive);
        Assert.Equal(1, await db.Vendors.CountAsync(x => x.VendorId == vendor.VendorId));
    }

    [Fact]
    public async Task UpdateVendorAsync_LeavesTheOldContactColumnsAndTheContactsAlone()
    {
        await using var db = _fixture.CreateContext();
        var userId = await SeedUserAsync(db);
        var vendor = new Vendor
        {
            Name = $"Old columns {Guid.NewGuid():N}", ContactName = "Pat Jones", ContactEmail = "pat@example.com", ContactPhone = "555-0100",
            IsActive = true, CreatedAtUtc = DateTime.UtcNow, Contacts = [new() { Name = "Sam", CreatedAtUtc = DateTime.UtcNow }]
        };
        db.Vendors.Add(vendor);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await NewService(db).UpdateVendorAsync(vendor.VendorId, new UpdateVendorRequest(vendor.Name, "Call first", true), userId);

        var saved = await ReadAsync(vendor.VendorId);
        Assert.Equal(("Pat Jones", "pat@example.com", "555-0100", "Call first"), (saved.ContactName, saved.ContactEmail, saved.ContactPhone, saved.Notes));
        Assert.Equal("Sam", Assert.Single(saved.Contacts).Name);
    }

    [Fact]
    public async Task CreateVendorAsync_SavesTheFirstContactWithTheVendorAndSkipsAnEmptyOne()
    {
        await using var db = _fixture.CreateContext();
        var userId = await SeedUserAsync(db);
        var service = NewService(db);

        var with = await service.CreateVendorAsync(Guid.NewGuid(),
            new CreateVendorRequest($"With {Guid.NewGuid():N}", null, new(" Pat Jones ", " Sales ", " pat@example.com ", " 555-0100 ")), userId);
        var without = await service.CreateVendorAsync(Guid.NewGuid(),
            new CreateVendorRequest($"Without {Guid.NewGuid():N}", null, new("", " ", null, null)), userId);

        var saved = await ReadAsync(with.VendorId);
        var contact = Assert.Single(saved.Contacts);
        Assert.Equal(("Pat Jones", "Sales", "pat@example.com", "555-0100"), (contact.Name, contact.Role, contact.Email, contact.Phone));
        Assert.Null(saved.ContactName);
        Assert.Null(saved.ContactEmail);
        Assert.Null(saved.ContactPhone);
        Assert.Empty((await ReadAsync(without.VendorId)).Contacts);
    }

    [Fact]
    public async Task CreateVendorAsync_SavesNothingWhenTheFirstContactIsRefused()
    {
        await using var db = _fixture.CreateContext();
        var userId = await SeedUserAsync(db);
        var name = $"Refused {Guid.NewGuid():N}";

        await Assert.ThrowsAsync<ArgumentException>(() => NewService(db).CreateVendorAsync(
            Guid.NewGuid(), new CreateVendorRequest(name, null, new(null, "Sales", null, null)), userId));

        Assert.False(await db.Vendors.AnyAsync(x => x.Name == name));
    }

    public static TheoryData<VendorContactRequest, string> RefusedContacts => new()
    {
        { new(null, null, null, null), "Enter a name, email or phone for the contact." },
        { new("  ", "Sales", "", " "), "Enter a name, email or phone for the contact." },
        { new(new string('x', 201), null, null, null), "Contact name cannot exceed 200 characters." },
        { new("Pat", new string('x', 101), null, null), "Contact role cannot exceed 100 characters." },
        { new(null, null, new string('x', 321), null), "Contact email cannot exceed 320 characters." },
        { new(null, null, null, new string('x', 51)), "Contact phone cannot exceed 50 characters." }
    };

    [Theory]
    [MemberData(nameof(RefusedContacts))]
    public async Task Contacts_NeedANameEmailOrPhoneWithinTheirLengths(VendorContactRequest request, string message)
    {
        await using var db = _fixture.CreateContext();
        var userId = await SeedUserAsync(db);
        var service = NewService(db);
        var vendor = await service.CreateVendorAsync(Guid.NewGuid(),
            new CreateVendorRequest($"Contacts {Guid.NewGuid():N}", null, new("Pat", null, null, null)), userId);
        var contactId = (await ReadAsync(vendor.VendorId)).Contacts[0].VendorContactId;

        Assert.StartsWith(message, (await Assert.ThrowsAsync<ArgumentException>(() =>
            service.AddContactAsync(Guid.NewGuid(), vendor.VendorId, request, userId))).Message);
        Assert.StartsWith(message, (await Assert.ThrowsAsync<ArgumentException>(() =>
            service.UpdateContactAsync(vendor.VendorId, contactId, request))).Message);

        Assert.Equal("Pat", Assert.Single((await ReadAsync(vendor.VendorId)).Contacts).Name);
    }

    [Fact]
    public async Task AddContactAsync_SentTwiceWithTheSameIdAddsOne()
    {
        await using var db = _fixture.CreateContext();
        var userId = await SeedUserAsync(db);
        var service = NewService(db);
        var vendor = await service.CreateVendorAsync(Guid.NewGuid(), new CreateVendorRequest($"Twice {Guid.NewGuid():N}", null, null), userId);
        var correlationId = Guid.NewGuid();

        await service.AddContactAsync(correlationId, vendor.VendorId, new("Pat", null, null, null), userId);
        await service.AddContactAsync(correlationId, vendor.VendorId, new("Pat", null, null, null), userId);

        Assert.Single((await ReadAsync(vendor.VendorId)).Contacts);
    }

    private static VendorService NewService(MaterialLedgerDbContext db) => new(db, new OperationLogGuard(db));

    private async Task<Vendor> ReadAsync(long vendorId)
    {
        await using var db = _fixture.CreateContext();
        return await db.Vendors.AsNoTracking().Include(x => x.Contacts).SingleAsync(x => x.VendorId == vendorId);
    }

    [Fact]
    public async Task CreateVendorAsync_ReplayReturnsRecordedVendorWithoutDuplicate()
    {
        await using var db = _fixture.CreateContext();
        var userId = await SeedUserAsync(db);
        var service = new VendorService(db, new OperationLogGuard(db));
        var correlationId = Guid.NewGuid();
        var request = new CreateVendorRequest($"Replay vendor {Guid.NewGuid():N}", null, null);

        var first = await service.CreateVendorAsync(correlationId, request, userId);
        var replay = await service.CreateVendorAsync(correlationId, request, userId);

        Assert.Equal(first.VendorId, replay.VendorId);
        Assert.Equal(1, await db.Vendors.CountAsync(x => x.VendorId == first.VendorId));
    }

    [Fact]
    public async Task CreateVendorAsync_ReplayByAnotherUserIsRejected()
    {
        await using var db = _fixture.CreateContext();
        var ownerId = await SeedUserAsync(db);
        var otherUserId = await SeedUserAsync(db);
        var service = new VendorService(db, new OperationLogGuard(db));
        var correlationId = Guid.NewGuid();
        var request = new CreateVendorRequest($"Owned vendor {Guid.NewGuid():N}", null, null);

        await service.CreateVendorAsync(correlationId, request, ownerId);

        await Assert.ThrowsAsync<OperationOwnershipException>(() =>
            service.CreateVendorAsync(correlationId, request, otherUserId));
    }

    [Fact]
    public async Task CreateVendorPartAsync_ReplayReturnsRecordedPartWithItsVendorOwnership()
    {
        await using var db = _fixture.CreateContext();
        var userId = await SeedUserAsync(db);
        var service = new VendorService(db, new OperationLogGuard(db));
        var vendor = await service.CreateVendorAsync(Guid.NewGuid(),
            new CreateVendorRequest($"Part owner {Guid.NewGuid():N}", null, null), userId);
        var correlationId = Guid.NewGuid();
        var request = new CreateVendorPartRequest(vendor.VendorId, "Owned part", null, null, null);

        var first = await service.CreateVendorPartAsync(correlationId, request, userId);
        var replay = await service.CreateVendorPartAsync(correlationId, request, userId);

        Assert.Equal(first.VendorPartId, replay.VendorPartId);
        Assert.Equal(vendor.VendorId, replay.VendorId);
        Assert.Equal(1, await db.VendorParts.CountAsync(x => x.VendorPartId == first.VendorPartId));
    }

    [Fact]
    public async Task FindOrCreateActiveVendorAsync_ConcurrentSameKeyReturnsOneVendor()
    {
        await using var setupDb = _fixture.CreateContext();
        var userId = await SeedUserAsync(setupDb);
        var vendorName = $"Concurrent vendor {Guid.NewGuid():N}";

        await using var firstDb = _fixture.CreateContext();
        await using var secondDb = _fixture.CreateContext();
        var firstService = new VendorService(firstDb, new OperationLogGuard(firstDb));
        var secondService = new VendorService(secondDb, new OperationLogGuard(secondDb));

        var created = await Task.WhenAll(
            firstService.FindOrCreateActiveVendorAsync(vendorName, userId),
            secondService.FindOrCreateActiveVendorAsync($"  {vendorName.ToLowerInvariant()}  ", userId));

        Assert.Equal(created[0].VendorId, created[1].VendorId);
        await using var verificationDb = _fixture.CreateContext();
        Assert.Equal(1, await verificationDb.Vendors.CountAsync(x => x.NormalizedName == vendorName.ToUpperInvariant()));
    }
}
