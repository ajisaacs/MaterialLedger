using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Data.Materials;

/// <summary>One acceptable catalog material; a null bound means no limit on that side.</summary>
public sealed record OpenNestAcceptanceEntryRequest(
    string MaterialFamily, string? Grade, string? Finish, decimal? MinThicknessIn = null, decimal? MaxThicknessIn = null);

/// <summary>Replaces the rule for an OpenNest material + grade. <see cref="Entries"/> are in rank order, preferred first.</summary>
public sealed record SaveOpenNestAcceptanceRuleRequest(string Material, string? Grade, IReadOnlyList<OpenNestAcceptanceEntryRequest> Entries);

/// <summary>A catalog material OpenNest may cut from. Rank 0 is an exact mapping; rule entries start at 1.</summary>
public sealed record OpenNestAcceptedSpec(long MaterialSpecId, int Rank);

/// <summary>
/// <see cref="Mapped"/> is true when an exact mapping or a rule exists for the key, even when no
/// active catalog material matches it. <see cref="Specs"/> are in rank order, each spec once.
/// </summary>
public sealed record OpenNestAcceptance(bool Mapped, IReadOnlyList<OpenNestAcceptedSpec> Specs);

/// <summary>
/// Rule-based acceptance of OpenNest materials. A rule names an OpenNest material + grade (no
/// thickness) and lists, in preference order, the catalog family/grade/finish combinations its
/// nests may be cut from. Substitution is only what the rule lists, so a rule for a better finish
/// leaves out the plainer ones. Resolving at a thickness finds, for each entry, the active specs
/// at that thickness (within <see cref="NestingStockQueryService.ThicknessToleranceIn"/>) and inside
/// the entry's range, which is how a sheet-only grade and a plate-only grade share one rule.
/// An approved exact mapping (<see cref="OpenNestMaterialKey.For"/>) comes first at rank 0.
/// </summary>
public sealed class OpenNestAcceptanceRuleService(MaterialLedgerDbContext db, OperationLogGuard operationLog)
{
    private const string ProcedureName = "SaveOpenNestAcceptanceRule";
    private const string DeleteProcedureName = "DeleteOpenNestAcceptanceRule";

    public async Task<OpenNestAcceptance> ResolveAsync(string material, string? grade, decimal thicknessIn,
        CancellationToken cancellationToken = default)
    {
        var exactKey = OpenNestMaterialKey.For(material, grade, thicknessIn);
        var ruleKey = OpenNestMaterialKey.ForRule(material, grade);

        var exactSpecId = await db.MaterialSpecExternalMappings
            .Where(x => x.ExternalSystem == "OpenNest" && x.ExternalKey == exactKey && x.Status == ExternalMappingStatus.Approved)
            .Select(x => (long?)x.MaterialSpecId)
            .SingleOrDefaultAsync(cancellationToken);
        var rule = await db.OpenNestAcceptanceRules
            .AsNoTracking()
            .Include(x => x.Entries)
            .SingleOrDefaultAsync(x => x.ExternalKey == ruleKey, cancellationToken);
        if (exactSpecId is null && rule is null)
            return new OpenNestAcceptance(false, []);

        var accepted = new List<OpenNestAcceptedSpec>();
        var seen = new HashSet<long>();
        if (exactSpecId is { } exact && await db.MaterialSpecs.AnyAsync(s => s.MaterialSpecId == exact && s.IsActive, cancellationToken))
        {
            accepted.Add(new OpenNestAcceptedSpec(exact, 0));
            seen.Add(exact);
        }

        foreach (var entry in rule?.Entries.OrderBy(e => e.Rank) ?? Enumerable.Empty<OpenNestAcceptanceEntry>())
        {
            var min = entry.MinThicknessIn;
            var max = entry.MaxThicknessIn;
            var specIds = await NestingStockQueryService
                .Matching(db.MaterialSpecs, entry.MaterialFamily, entry.Grade, entry.Finish, thicknessIn)
                .Where(s => (min == null || s.ThicknessIn >= min) && (max == null || s.ThicknessIn <= max))
                .OrderBy(s => s.ThicknessIn).ThenBy(s => s.MaterialSpecId)
                .Select(s => s.MaterialSpecId)
                .ToListAsync(cancellationToken);
            foreach (var specId in specIds.Where(seen.Add))
                accepted.Add(new OpenNestAcceptedSpec(specId, entry.Rank));
        }

        return new OpenNestAcceptance(true, accepted);
    }

    public async Task SaveAsync(Guid correlationId, SaveOpenNestAcceptanceRuleRequest request, int updatedBy)
    {
        var externalKey = OpenNestMaterialKey.ForRule(request.Material, request.Grade);
        if (request.Entries is not { Count: > 0 })
            throw new InvalidOperationException("List at least one acceptable catalog material.");
        foreach (var entry in request.Entries)
        {
            if (string.IsNullOrWhiteSpace(entry.MaterialFamily))
                throw new InvalidOperationException("Every acceptable material needs a material family.");
            if (entry.MinThicknessIn <= 0 || entry.MaxThicknessIn <= 0)
                throw new InvalidOperationException("Thickness limits must be greater than zero.");
            if (entry.MinThicknessIn > entry.MaxThicknessIn)
                throw new InvalidOperationException("The minimum thickness cannot be above the maximum.");
        }

        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request))));
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var outcome = await operationLog.CheckAsync(correlationId, ProcedureName, payloadHash, updatedBy);
        if (outcome.Kind == OperationLogOutcomeKind.Replay)
        {
            await transaction.CommitAsync();
            return;
        }

        var rule = await db.OpenNestAcceptanceRules.Include(x => x.Entries).SingleOrDefaultAsync(x => x.ExternalKey == externalKey);
        if (rule is null)
        {
            rule = new OpenNestAcceptanceRule { ExternalKey = externalKey };
            db.OpenNestAcceptanceRules.Add(rule);
        }
        else
        {
            // Delete the old ranks first: (rule, rank) is unique.
            db.OpenNestAcceptanceEntries.RemoveRange(rule.Entries);
            await db.SaveChangesAsync();
        }

        rule.Entries = request.Entries.Select((e, i) => new OpenNestAcceptanceEntry
        {
            Rank = i + 1,
            MaterialFamily = e.MaterialFamily.Trim(),
            Grade = string.IsNullOrWhiteSpace(e.Grade) ? null : e.Grade.Trim(),
            Finish = string.IsNullOrWhiteSpace(e.Finish) ? null : e.Finish.Trim(),
            MinThicknessIn = e.MinThicknessIn,
            MaxThicknessIn = e.MaxThicknessIn,
        }).ToList();
        rule.UpdatedAtUtc = DateTime.UtcNow;
        rule.UpdatedBy = updatedBy;
        operationLog.Record(correlationId, ProcedureName, payloadHash,
            JsonSerializer.Serialize(new { ExternalKey = externalKey, Entries = request.Entries.Count }), updatedBy);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    /// <summary>
    /// Deletes a rule and its entries. Exact mappings for the same material are left alone, so a
    /// mapped thickness still resolves at rank 0.
    /// </summary>
    public async Task DeleteAsync(Guid correlationId, long openNestAcceptanceRuleId, int deletedBy)
    {
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { OpenNestAcceptanceRuleId = openNestAcceptanceRuleId }))));
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var outcome = await operationLog.CheckAsync(correlationId, DeleteProcedureName, payloadHash, deletedBy);
        if (outcome.Kind == OperationLogOutcomeKind.Replay)
        {
            await transaction.CommitAsync();
            return;
        }

        var rule = await db.OpenNestAcceptanceRules.Include(x => x.Entries)
            .SingleOrDefaultAsync(x => x.OpenNestAcceptanceRuleId == openNestAcceptanceRuleId)
            ?? throw new InvalidOperationException("That acceptance rule no longer exists.");
        db.OpenNestAcceptanceEntries.RemoveRange(rule.Entries);
        db.OpenNestAcceptanceRules.Remove(rule);
        operationLog.Record(correlationId, DeleteProcedureName, payloadHash,
            JsonSerializer.Serialize(new { rule.ExternalKey, Entries = rule.Entries.Count }), deletedBy);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }
}
