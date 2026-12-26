using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MaterialLedger.Data.Idempotency;
using MaterialLedger.Data.Models;
using MaterialLedger.Data.Reservations;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Data.Inventory;

public enum StockRemovalReason { Scrapped, NotFound, EnteredByMistake }

/// <summary>
/// Corrections to stock that is already recorded: still here, moved, wrong quantity or size, out of
/// quarantine, or gone. Each one writes a ledger transaction. The person making it has just looked at
/// the material, so each also refreshes the last-observed date and closes the attention items it settles.
/// </summary>
public sealed class InventoryAdjustmentService(MaterialLedgerDbContext db, OperationLogGuard operationLog)
{
    public const string StillHereReason = "Still here";
    public const string CorrectedReason = "Corrected";
    public const string QuarantineReleasedReason = "Released from quarantine";
    public const int NotesMaxLength = 1000;

    private static readonly InventoryLocationType[] StorageLocationTypes =
    [
        InventoryLocationType.Shelf, InventoryLocationType.Bay, InventoryLocationType.Staging
    ];

    private static readonly MaterialExceptionType[] SettledByObservation = [MaterialExceptionType.StaleObservation];
    private static readonly MaterialExceptionType[] SettledByReview =
    [
        MaterialExceptionType.StaleObservation, MaterialExceptionType.QuarantinedMaterial, MaterialExceptionType.OutcomeUnknown
    ];

    /// <summary>Confirms that every listed item is still where the ledger says, or none of them.</summary>
    public async Task ConfirmStillHereAsync(Guid correlationId, IReadOnlyCollection<long> inventoryItemIds, int userId)
    {
        var ids = inventoryItemIds.Distinct().Order().ToArray();
        if (ids.Length == 0)
            throw new InvalidOperationException("Choose at least one item to confirm.");

        await RunAsync(correlationId, "ConfirmStillHere", ids, userId, async now =>
        {
            var items = await db.InventoryItems.Where(x => ids.Contains(x.InventoryItemId)).ToListAsync();
            if (items.Count != ids.Length)
                throw new InvalidOperationException("One or more of these items no longer exist.");
            foreach (var item in items) EnsureInStock(item);

            foreach (var item in items)
                Record(item, MaterialTransactionType.Adjustment, StillHereReason, 0m, null, userId, now);
            await SettleExceptionsAsync(ids, SettledByObservation, StillHereReason, userId, now);
        });
    }

    /// <summary>Moves an item to another slot. Allowed while it is held: the hold follows the item.</summary>
    public Task MoveAsync(Guid correlationId, long inventoryItemId, byte[] expectedRowVersion, long locationId, string? notes, int userId) =>
        RunOnItemAsync(correlationId, "MoveInventoryItem", inventoryItemId, expectedRowVersion, new { locationId, notes }, notes, userId, async (item, now) =>
        {
            var destination = await db.InventoryLocations.FindAsync(locationId);
            if (destination is null || !destination.IsActive || !StorageLocationTypes.Contains(destination.LocationType))
                throw new InvalidOperationException("Choose an active material slot to move this item to.");
            if (item.InventoryLocationId == locationId)
                throw new InvalidOperationException($"Item '{item.PublicItemCode}' is already in {destination.LocationCode}.");

            var previousLocationId = item.InventoryLocationId;
            var previousCode = await db.InventoryLocations.Where(x => x.InventoryLocationId == previousLocationId)
                .Select(x => x.LocationCode).SingleAsync();
            item.InventoryLocationId = locationId;
            var transaction = Record(item, MaterialTransactionType.Transfer, $"{previousCode} → {destination.LocationCode}", 0m, notes, userId, now);
            transaction.RelatedInventoryLocationId = previousLocationId;
            await SettleExceptionsAsync([inventoryItemId], SettledByObservation, "Moved", userId, now);
        });

    /// <summary>
    /// Sets the counted quantity and measured size. A single sheet or drop is always one piece, and
    /// a size cannot change under an open hold because the work was planned on it.
    /// </summary>
    public Task CorrectAsync(Guid correlationId, long inventoryItemId, byte[] expectedRowVersion,
        decimal quantity, decimal? usableWidthIn, decimal? usableLengthIn, string? notes, int userId) =>
        RunOnItemAsync(correlationId, "CorrectInventoryItem", inventoryItemId, expectedRowVersion,
            new { quantity, usableWidthIn, usableLengthIn, notes }, notes, userId, async (item, now) =>
        {
            decimal? width = usableWidthIn is null ? null : decimal.Round(usableWidthIn.Value, 3);
            decimal? length = usableLengthIn is null ? null : decimal.Round(usableLengthIn.Value, 3);
            if (quantity < 1 || quantity != decimal.Truncate(quantity))
                throw new InvalidOperationException("Quantity must be a whole number of at least 1. Use Remove from stock when nothing is left.");
            if (item.ItemKind != InventoryItemKind.FullSheetBundle && quantity != 1)
                throw new InvalidOperationException($"Item '{item.PublicItemCode}' is a single piece. Add the other sheets as their own item.");
            if ((width is null) != (length is null) || width <= 0 || length <= 0)
                throw new InvalidOperationException("Enter both a width and a length greater than zero.");
            if (item.ItemKind == InventoryItemKind.Drop && width is null)
                throw new InvalidOperationException("A drop needs a usable width and length.");

            var openHolds = await CountOpenHoldsAsync(inventoryItemId);
            if (quantity < openHolds)
                throw new InvalidOperationException($"Item '{item.PublicItemCode}' has {openHolds} open holds. Release some before setting the quantity to {quantity:0}.");
            if (openHolds > 0 && (width != item.UsableWidthIn || length != item.UsableLengthIn))
                throw new InvalidOperationException($"Item '{item.PublicItemCode}' is held for work planned on its current size. Release the hold before changing the size.");

            var delta = quantity - item.QuantityOnHand;
            var changes = new List<string>();
            if (delta != 0) changes.Add($"{item.QuantityOnHand:0.###} → {quantity:0.###}");
            if (width != item.UsableWidthIn || length != item.UsableLengthIn)
                changes.Add($"{Size(item.UsableWidthIn, item.UsableLengthIn)} → {Size(width, length)}");
            item.QuantityOnHand = quantity;
            item.UsableWidthIn = width;
            item.UsableLengthIn = length;
            Record(item, MaterialTransactionType.Adjustment, changes.Count == 0 ? CorrectedReason : $"{CorrectedReason}: {string.Join(", ", changes)}", delta, notes, userId, now);
            await SettleExceptionsAsync([inventoryItemId], SettledByObservation, CorrectedReason, userId, now);
        });

    /// <summary>Puts a quarantined item back into usable stock after someone has checked it.</summary>
    public Task ReleaseFromQuarantineAsync(Guid correlationId, long inventoryItemId, byte[] expectedRowVersion, string? notes, int userId) =>
        RunOnItemAsync(correlationId, "ReleaseFromQuarantine", inventoryItemId, expectedRowVersion, new { notes }, notes, userId, async (item, now) =>
        {
            if (item.Status != InventoryItemStatus.Quarantined)
                throw new InvalidOperationException($"Item '{item.PublicItemCode}' is not quarantined.");

            var stillHeld = item.ItemKind != InventoryItemKind.FullSheetBundle && await CountOpenHoldsAsync(inventoryItemId) > 0;
            item.Status = stillHeld ? InventoryItemStatus.Reserved : InventoryItemStatus.Available;
            Record(item, MaterialTransactionType.Adjustment, QuarantineReleasedReason, 0m, notes, userId, now);
            await SettleExceptionsAsync([inventoryItemId], SettledByReview, QuarantineReleasedReason, userId, now);
        });

    /// <summary>Takes the whole item out of stock. Its row and history stay.</summary>
    public Task RemoveAsync(Guid correlationId, long inventoryItemId, byte[] expectedRowVersion, StockRemovalReason reason, string? notes, int userId) =>
        RunOnItemAsync(correlationId, "RemoveInventoryItem", inventoryItemId, expectedRowVersion, new { reason, notes }, notes, userId, async (item, now) =>
        {
            var reasonText = reason switch
            {
                StockRemovalReason.Scrapped => "Scrapped",
                StockRemovalReason.NotFound => "Not found",
                StockRemovalReason.EnteredByMistake => "Entered by mistake",
                _ => throw new InvalidOperationException("Choose why this item is leaving stock.")
            };
            var openHolds = await CountOpenHoldsAsync(inventoryItemId);
            if (openHolds > 0)
                throw new InvalidOperationException($"Item '{item.PublicItemCode}' has {openHolds} open hold{(openHolds == 1 ? "" : "s")}. Release or close {(openHolds == 1 ? "it" : "them")} first.");

            var removed = item.QuantityOnHand;
            item.QuantityOnHand = 0;
            item.Status = InventoryItemStatus.Scrapped;
            Record(item, reason == StockRemovalReason.Scrapped ? MaterialTransactionType.Scrap : MaterialTransactionType.Adjustment,
                reasonText, -removed, notes, userId, now);
            await SettleExceptionsAsync([inventoryItemId], SettledByReview, reasonText, userId, now);
        });

    private Task RunOnItemAsync(Guid correlationId, string operation, long inventoryItemId, byte[] expectedRowVersion,
        object payload, string? notes, int userId, Func<InventoryItem, DateTime, Task> apply)
    {
        if (notes?.Length > NotesMaxLength)
            throw new InvalidOperationException($"Notes can be at most {NotesMaxLength} characters.");

        return RunAsync(correlationId, operation, new { inventoryItemId, rowVersion = Convert.ToHexString(expectedRowVersion), payload }, userId, async now =>
        {
            var item = await db.InventoryItems.FirstOrDefaultAsync(x => x.InventoryItemId == inventoryItemId)
                ?? throw new InvalidOperationException($"Inventory item {inventoryItemId} does not exist.");
            EnsureInStock(item);
            if (!item.RowVersion.SequenceEqual(expectedRowVersion))
                throw new InvalidOperationException($"Item '{item.PublicItemCode}' was changed by someone else. Check it and try again.");
            await apply(item, now);
        });
    }

    private async Task RunAsync(Guid correlationId, string operation, object payload, int userId, Func<DateTime, Task> apply)
    {
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload))));
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var outcome = await operationLog.CheckAsync(correlationId, operation, payloadHash, userId);
        if (outcome.Kind == OperationLogOutcomeKind.Unseen)
        {
            await apply(DateTime.UtcNow);
            operationLog.Record(correlationId, operation, payloadHash, "{}", userId);
            await db.SaveChangesAsync();
        }
        await transaction.CommitAsync();
    }

    private static string Size(decimal? width, decimal? length) =>
        width is null || length is null ? "no size" : $"{width:0.###} × {length:0.###}";

    private static void EnsureInStock(InventoryItem item)
    {
        if (item.Status is InventoryItemStatus.Depleted or InventoryItemStatus.Scrapped)
            throw new InvalidOperationException($"Item '{item.PublicItemCode}' is no longer in stock.");
    }

    private Task<int> CountOpenHoldsAsync(long inventoryItemId)
    {
        var openStatuses = NestOpenHoldQueryService.OpenStatuses.ToArray();
        return db.MaterialReservations.CountAsync(r => r.InventoryItemId == inventoryItemId && openStatuses.Contains(r.Status));
    }

    private MaterialTransaction Record(InventoryItem item, MaterialTransactionType type, string reason, decimal quantityDelta, string? notes, int userId, DateTime now)
    {
        item.LastObservedAtUtc = now;
        item.LastObservedBy = userId;
        var transaction = new MaterialTransaction
        {
            OccurredAtUtc = now,
            RecordedAtUtc = now,
            RecordedBy = userId,
            TransactionType = type,
            InventoryItemId = item.InventoryItemId,
            SheetLotId = item.SheetLotId,
            QuantityDelta = quantityDelta,
            GeometryWidthInSnapshot = item.UsableWidthIn,
            GeometryLengthInSnapshot = item.UsableLengthIn,
            ReasonCode = reason.Length <= 100 ? reason : reason[..100],
            Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(),
            SourceSystem = MaterialTransactionSourceSystem.OperatorUI
        };
        db.MaterialTransactions.Add(transaction);
        return transaction;
    }

    private async Task SettleExceptionsAsync(long[] inventoryItemIds, MaterialExceptionType[] types, string resolution, int userId, DateTime now)
    {
        var open = await db.MaterialExceptions
            .Where(x => x.Status == MaterialExceptionStatus.Open && x.InventoryItemId != null
                && inventoryItemIds.Contains(x.InventoryItemId.Value) && types.Contains(x.ExceptionType))
            .ToListAsync();
        foreach (var exception in open)
        {
            exception.Status = MaterialExceptionStatus.Fixed;
            exception.ResolvedAtUtc = now;
            exception.ResolvedBy = userId;
            exception.ResolutionNotes = resolution;
        }
    }
}
