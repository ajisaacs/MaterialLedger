using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Materials;
using MaterialLedger.Data.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MaterialLedger.Tests;

public sealed class OpenNestRuleKeyTests
{
    [Theory]
    [InlineData("  Mild  Steel ", "HR", "mild steel|hr")]
    [InlineData("Steel", "  HR   P&O ", "steel|hr p&o")]
    [InlineData("Steel", null, "steel|")]
    public void ForRule_normalizes_like_For_without_the_thickness(string material, string? grade, string expected)
    {
        Assert.Equal(expected, OpenNestMaterialKey.ForRule(material, grade));
        Assert.StartsWith(expected + "|", OpenNestMaterialKey.For(material, grade, .25m));
    }
}

[Trait("Category", "Integration")]
public sealed class OpenNestAcceptanceRuleServiceTests : IClassFixture<SqlServerTestDatabaseFixture>
{
    private readonly SqlServerTestDatabaseFixture _fixture;
    public OpenNestAcceptanceRuleServiceTests(SqlServerTestDatabaseFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task SaveAsync_replaces_the_entries_in_rank_order_and_resolve_matches_case_insensitively()
    {
        await using var db = _fixture.CreateContext();
        var (user, family) = await SeedUserAsync(db);
        var hr = new MaterialSpec { MaterialFamily = family, Grade = "A1011", Finish = "HR", ThicknessIn = .0598m, DisplayName = "HR 16", IsActive = true };
        var po = new MaterialSpec { MaterialFamily = family, Grade = "A1011", Finish = "P&O", ThicknessIn = .0598m, DisplayName = "PO 16", IsActive = true };
        var a36 = new MaterialSpec { MaterialFamily = family, Grade = "A36", Finish = "HR", ThicknessIn = .25m, DisplayName = "A36 1/4", IsActive = true };
        db.AddRange(hr, po, a36);
        await db.SaveChangesAsync();
        var service = new OpenNestAcceptanceRuleService(db, new OperationLogGuard(db));
        var material = $"Rule {family}";

        await service.SaveAsync(Guid.NewGuid(), new SaveOpenNestAcceptanceRuleRequest(material, "HR",
            [new(family, "A1011", "HR"), new(family, "A36", "HR", .1875m)]), user.AppUserId);
        await service.SaveAsync(Guid.NewGuid(), new SaveOpenNestAcceptanceRuleRequest($"  {material.ToUpperInvariant()} ", "hr",
            [new(family.ToLowerInvariant(), "a1011", "hr"), new(family, "A1011", "P&O"), new(family, "A36", "HR", .1875m, 2m)]), user.AppUserId);

        var rule = await db.OpenNestAcceptanceRules.AsNoTracking().Include(x => x.Entries)
            .SingleAsync(x => x.ExternalKey == OpenNestMaterialKey.ForRule(material, "HR"));
        Assert.Equal(new[] { (1, "a1011", "hr"), (2, "A1011", "P&O"), (3, "A36", "HR") },
            rule.Entries.OrderBy(e => e.Rank).Select(e => (e.Rank, e.Grade!, e.Finish!)));
        Assert.Equal(2m, rule.Entries.Single(e => e.Rank == 3).MaxThicknessIn);

        var gauge = await service.ResolveAsync(material, "HR", .0598m);
        Assert.True(gauge.Mapped);
        Assert.Equal(new[] { new OpenNestAcceptedSpec(hr.MaterialSpecId, 1), new OpenNestAcceptedSpec(po.MaterialSpecId, 2) }, gauge.Specs);

        var plate = await service.ResolveAsync(material, "HR", .25m);
        Assert.Equal(new[] { new OpenNestAcceptedSpec(a36.MaterialSpecId, 3) }, plate.Specs);

        Assert.False((await service.ResolveAsync(material, "HR P&O", .0598m)).Mapped);
    }

    [Fact]
    public async Task SaveAsync_replays_a_repeated_correlation_id()
    {
        await using var db = _fixture.CreateContext();
        var (user, family) = await SeedUserAsync(db);
        var service = new OpenNestAcceptanceRuleService(db, new OperationLogGuard(db));
        var material = $"Replay {family}";
        var correlationId = Guid.NewGuid();
        var first = new SaveOpenNestAcceptanceRuleRequest(material, "", [new(family, "A36", null)]);

        await service.SaveAsync(correlationId, first, user.AppUserId);
        await service.SaveAsync(Guid.NewGuid(), new SaveOpenNestAcceptanceRuleRequest(material, "", [new(family, "A572", null)]), user.AppUserId);
        await service.SaveAsync(correlationId, first, user.AppUserId);

        var entry = await db.OpenNestAcceptanceEntries.AsNoTracking().SingleAsync(x => x.Rule!.ExternalKey == OpenNestMaterialKey.ForRule(material, ""));
        Assert.Equal("A572", entry.Grade);
    }

    [Fact]
    public async Task SaveAsync_rejects_empty_lists_blank_families_and_bad_ranges()
    {
        await using var db = _fixture.CreateContext();
        var (user, family) = await SeedUserAsync(db);
        var service = new OpenNestAcceptanceRuleService(db, new OperationLogGuard(db));
        var material = $"Reject {family}";

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(Guid.NewGuid(),
            new SaveOpenNestAcceptanceRuleRequest(material, "HR", []), user.AppUserId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(Guid.NewGuid(),
            new SaveOpenNestAcceptanceRuleRequest(material, "HR", [new(" ", "A36", "HR")]), user.AppUserId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(Guid.NewGuid(),
            new SaveOpenNestAcceptanceRuleRequest(material, "HR", [new(family, "A36", "HR", .5m, .25m)]), user.AppUserId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(Guid.NewGuid(),
            new SaveOpenNestAcceptanceRuleRequest(material, "HR", [new(family, "A36", "HR", 0m)]), user.AppUserId));

        Assert.False(await db.OpenNestAcceptanceRules.AnyAsync(x => x.ExternalKey == OpenNestMaterialKey.ForRule(material, "HR")));
    }

    [Fact]
    public async Task DeleteAsync_removes_the_rule_and_its_entries_but_keeps_exact_mappings()
    {
        await using var db = _fixture.CreateContext();
        var (user, family) = await SeedUserAsync(db);
        var gauge = new MaterialSpec { MaterialFamily = family, Grade = "A1011", Finish = "HR", ThicknessIn = .0598m, DisplayName = "HR 16", IsActive = true };
        var mapped = new MaterialSpec { MaterialFamily = family, Grade = "A36", ThicknessIn = .25m, DisplayName = "A36 1/4", IsActive = true };
        db.AddRange(gauge, mapped);
        await db.SaveChangesAsync();
        var service = new OpenNestAcceptanceRuleService(db, new OperationLogGuard(db));
        var material = $"Delete {family}";
        db.MaterialSpecExternalMappings.Add(new MaterialSpecExternalMapping
        {
            ExternalSystem = "OpenNest", ExternalKey = OpenNestMaterialKey.For(material, "HR", .25m),
            MaterialSpecId = mapped.MaterialSpecId, Status = ExternalMappingStatus.Approved,
        });
        await db.SaveChangesAsync();
        await service.SaveAsync(Guid.NewGuid(), new SaveOpenNestAcceptanceRuleRequest(material, "HR",
            [new(family, "A1011", "HR"), new(family, "A36", null)]), user.AppUserId);
        var ruleId = await db.OpenNestAcceptanceRules.Where(x => x.ExternalKey == OpenNestMaterialKey.ForRule(material, "HR"))
            .Select(x => x.OpenNestAcceptanceRuleId).SingleAsync();
        var correlationId = Guid.NewGuid();

        await service.DeleteAsync(correlationId, ruleId, user.AppUserId);

        Assert.False(await db.OpenNestAcceptanceRules.AnyAsync(x => x.OpenNestAcceptanceRuleId == ruleId));
        Assert.False(await db.OpenNestAcceptanceEntries.AnyAsync(x => x.OpenNestAcceptanceRuleId == ruleId));
        Assert.False((await service.ResolveAsync(material, "HR", .0598m)).Mapped);
        var exact = await service.ResolveAsync(material, "HR", .25m);
        Assert.Equal(new[] { new OpenNestAcceptedSpec(mapped.MaterialSpecId, 0) }, exact.Specs);
        Assert.Equal(1, await db.OperationLogs.CountAsync(x => x.CorrelationId == correlationId && x.ProcedureName == "DeleteOpenNestAcceptanceRule"));
    }

    [Fact]
    public async Task DeleteAsync_replays_a_repeated_correlation_id_and_rejects_a_missing_rule()
    {
        await using var db = _fixture.CreateContext();
        var (user, family) = await SeedUserAsync(db);
        var service = new OpenNestAcceptanceRuleService(db, new OperationLogGuard(db));
        var material = $"Delete replay {family}";
        await service.SaveAsync(Guid.NewGuid(), new SaveOpenNestAcceptanceRuleRequest(material, "", [new(family, "A36", null)]), user.AppUserId);
        var ruleId = await db.OpenNestAcceptanceRules.Where(x => x.ExternalKey == OpenNestMaterialKey.ForRule(material, ""))
            .Select(x => x.OpenNestAcceptanceRuleId).SingleAsync();
        var correlationId = Guid.NewGuid();

        await service.DeleteAsync(correlationId, ruleId, user.AppUserId);
        await service.DeleteAsync(correlationId, ruleId, user.AppUserId);

        Assert.Equal(1, await db.OperationLogs.CountAsync(x => x.CorrelationId == correlationId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteAsync(Guid.NewGuid(), ruleId, user.AppUserId));
        await Assert.ThrowsAsync<OperationConflictException>(() => service.DeleteAsync(correlationId, ruleId + 1, user.AppUserId));
    }

    private static async Task<(AppUser User, string Family)> SeedUserAsync(Data.MaterialLedgerDbContext db)
    {
        var user = new AppUser { Username = $"rule-{Guid.NewGuid():N}", DisplayName = "Rule Editor", PasswordHash = "hash", Role = AppUserRole.Manager };
        db.Add(user);
        await db.SaveChangesAsync();
        return (user, $"Fam-{Guid.NewGuid():N}"[..20]);
    }
}
