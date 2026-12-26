using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MaterialLedger.Data.Idempotency;

/// <summary>
/// A serializable transaction, or the caller's when one is already open. A joined transaction
/// commits and rolls back with its owner, so several operations can succeed or fail as one.
/// </summary>
public sealed class SerializableTransaction : IAsyncDisposable
{
    private readonly IDbContextTransaction? _owned;
    private SerializableTransaction(IDbContextTransaction? owned) => _owned = owned;

    public static async Task<SerializableTransaction> BeginOrJoinAsync(MaterialLedgerDbContext db) =>
        new(db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable) : null);

    public Task CommitAsync() => _owned?.CommitAsync() ?? Task.CompletedTask;
    public ValueTask DisposeAsync() => _owned?.DisposeAsync() ?? ValueTask.CompletedTask;
}
