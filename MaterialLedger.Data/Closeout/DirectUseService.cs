using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Data.Closeout;

/// <param name="Drops">Usable drops left over from all of the sheets together; empty when nothing usable remains.</param>
public sealed record UseStockRequest(
    long InventoryItemId,
    byte[] ExpectedRowVersion,
    int Quantity,
    IReadOnlyList<UsableDropRequest> Drops,
    string? WorkReference,
    ReservationEquipment? Equipment,
    string? Notes);

public sealed record UseStockResult(int Quantity, IReadOnlyList<string> DropCodes);

/// <summary>
/// Records sheets that were cut without a hold being made first. Each sheet still gets a hold and a
/// cut result, so history, consumption and availability work as they do for planned work, but all of
/// it is saved together or not at all.
/// </summary>
public sealed class DirectUseService(
    MaterialLedgerDbContext db,
    OperationLogGuard operationLog,
    ReservationService reservations,
    CloseoutService closeout,
    InventoryAdjustmentService adjustments,
    int freshnessThresholdDays)
{
    private const string Operation = "UseStock";
    private const int MaxAttempts = 5;
    private const int SqlDeadlock = 1205;
    public const int WorkReferenceMaxLength = 100;

    public async Task<UseStockResult> UseAsync(Guid correlationId, UseStockRequest request, int userId)
    {
        if (request.Quantity < 1)
            throw new InvalidOperationException("Enter how many sheets were used.");
        if (request.WorkReference?.Trim().Length > WorkReferenceMaxLength)
            throw new InvalidOperationException($"The job or drawing can be at most {WorkReferenceMaxLength} characters.");
        if (request.Notes?.Length > InventoryAdjustmentService.NotesMaxLength)
            throw new InvalidOperationException($"Notes can be at most {InventoryAdjustmentService.NotesMaxLength} characters.");

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await UseInTransactionAsync(correlationId, request, userId);
            }
            catch (Exception ex)
            {
                // Steps before the failure were saved and rolled back; the context must not keep them.
                db.ChangeTracker.Clear();
                // A deadlock victim was rolled back whole, so it can run again. The same id means a
                // repeat of a request that won the deadlock returns that result instead of using more.
                if (attempt == MaxAttempts || db.Database.CurrentTransaction is not null || !IsDeadlock(ex))
                    throw;
            }
            await Task.Delay(Random.Shared.Next(20, 100) * attempt);
        }
    }

    /// <summary>For forms that keep their id: sending one again returns the first result instead of saving twice.</summary>
    public const string SubmitAgainMessage = "This may already be saved. Submit again to check; it will not be saved twice.";

    /// <summary>Another request touched the same rows and this one was rolled back whole, so it is safe to send again.</summary>
    public static bool IsDeadlock(Exception exception) => DatabaseError(exception)?.Number == SqlDeadlock;

    /// <summary>The SQL Server error behind an exception, if any. EF wraps deadlocks in several exception types.</summary>
    public static SqlException? DatabaseError(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
            if (exception is SqlException sql) return sql;
        return null;
    }

    private async Task<UseStockResult> UseInTransactionAsync(Guid correlationId, UseStockRequest request, int userId)
    {
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request))));
        await using var transaction = await SerializableTransaction.BeginOrJoinAsync(db);
        var outcome = await operationLog.CheckAsync(correlationId, Operation, payloadHash, userId);
        if (outcome.Kind == OperationLogOutcomeKind.Replay)
        {
            await transaction.CommitAsync();
            return JsonSerializer.Deserialize<UseStockResult>(outcome.ResultSummary!)!;
        }

        var item = await db.InventoryItems.FirstOrDefaultAsync(x => x.InventoryItemId == request.InventoryItemId)
            ?? throw new InvalidOperationException($"Inventory item {request.InventoryItemId} does not exist.");
        if (!item.RowVersion.SequenceEqual(request.ExpectedRowVersion))
            throw new InvalidOperationException($"Item '{item.PublicItemCode}' was changed by someone else. Check it and try again.");
        var openStatuses = NestOpenHoldQueryService.OpenStatuses.ToArray();
        var free = item.QuantityOnHand - await db.MaterialReservations.CountAsync(r =>
            r.InventoryItemId == item.InventoryItemId && openStatuses.Contains(r.Status));
        if (request.Quantity > free)
            throw new InvalidOperationException($"Item '{item.PublicItemCode}' has {free:0.###} free, so {request.Quantity} cannot be used.");

        // Whoever just cut it has seen it.
        if (MaterialFreshness.IsStale(item.LastObservedAtUtc, freshnessThresholdDays))
            await adjustments.ConfirmStillHereAsync(Guid.NewGuid(), [item.InventoryItemId], userId);

        var workReference = string.IsNullOrWhiteSpace(request.WorkReference) ? null : request.WorkReference.Trim();
        IReadOnlyList<string> dropCodes = [];
        for (var sheet = 1; sheet <= request.Quantity; sheet++)
        {
            // This operation's own log row guards a repeat, so the steps inside use fresh ids.
            var hold = await reservations.CreateReservationAsync(Guid.NewGuid(), new CreateReservationRequest(
                item.InventoryItemId, null, workReference, null, request.Equipment, null, null, null, null), userId);
            var holdId = hold.Result.MaterialReservationId;
            var rowVersion = (await db.MaterialReservations.FirstAsync(x => x.MaterialReservationId == holdId)).RowVersion;
            var leavesDrops = sheet == request.Quantity && request.Drops.Count > 0;
            var result = await closeout.CloseoutConsumptionAsync(Guid.NewGuid(), new CloseoutConsumptionRequest(
                holdId, rowVersion, leavesDrops ? ProductionConsumptionOutcome.UsableDropCreated : ProductionConsumptionOutcome.AllConsumed,
                null, null, null, request.Notes, leavesDrops ? request.Drops : null), userId);
            if (leavesDrops) dropCodes = result.RemnantPublicItemCodes;
        }

        var used = new UseStockResult(request.Quantity, dropCodes);
        operationLog.Record(correlationId, Operation, payloadHash, JsonSerializer.Serialize(used), userId);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return used;
    }
}
