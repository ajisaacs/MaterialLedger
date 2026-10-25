using System.Collections.Concurrent;
using System.Text.Json;

namespace MaterialLedger.Web.Services;

/// <summary>Nests OpenNest marks cut, among the ones asked about. Unavailable when OpenNest could not answer.</summary>
public sealed record OpenNestCutLookup(IReadOnlySet<Guid> CutNestIds, bool Unavailable)
{
    public static readonly OpenNestCutLookup None = new(new HashSet<Guid>(), false);

    public bool IsCut(Guid? nestId) => nestId is Guid id && CutNestIds.Contains(id);
}

/// <summary>Cut nests matching the wanted IDs. Truncated when the page bound stopped the scan before OpenNest's last page.</summary>
public sealed record OpenNestCutSearch(IReadOnlyList<OpenNestRecord> Nests, bool Truncated);

/// <summary>
/// Read-only questions about which OpenNest nests are Has Been Cut. It never writes to OpenNest
/// and never changes a hold; pages use it only to flag holds that need closeout.
/// </summary>
public sealed class OpenNestCutNestService(OpenNestClient openNest)
{
    public const string CutStatus = "hasBeenCut";
    // OpenNest pages at most 100 nests per request.
    public const int PageSize = 100;
    public const int MaxPages = 10;
    private const int MaxConcurrentLookups = 4;
    private static readonly TimeSpan LookupBudget = TimeSpan.FromSeconds(5);

    public static bool IsCut(string? status) => string.Equals(status, CutStatus, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Pages through OpenNest's cut nests (newest first, optionally searched) and keeps those in
    /// <paramref name="nestIds"/>. Stops once every wanted nest is found or after <see cref="MaxPages"/> pages.
    /// OpenNest errors propagate so the caller can report them.
    /// </summary>
    public async Task<OpenNestCutSearch> FindCutNestsAsync(IReadOnlySet<Guid> nestIds, string? search, CancellationToken ct)
    {
        if (nestIds.Count == 0) return new([], false);

        var found = new Dictionary<Guid, OpenNestRecord>();
        for (var pageIndex = 0; pageIndex < MaxPages; pageIndex++)
        {
            var offset = pageIndex * PageSize;
            var page = await openNest.QueryNestsAsync(new OpenNestQuery(CutStatus, search, offset, PageSize), ct);
            foreach (var nest in page.Items.Where(n => nestIds.Contains(n.Id))) found.TryAdd(nest.Id, nest);

            var lastPage = page.Items.Count < PageSize || offset + page.Items.Count >= page.Total;
            if (lastPage || found.Count >= nestIds.Count) return new(found.Values.ToList(), false);
        }
        return new(found.Values.ToList(), true);
    }

    /// <summary>
    /// Looks up each distinct nest and returns the cut ones. Never throws for OpenNest trouble:
    /// an error, bad reply or slow server gives <see cref="OpenNestCutLookup.Unavailable"/> instead.
    /// </summary>
    public async Task<OpenNestCutLookup> FindCutAmongAsync(IEnumerable<Guid> nestIds, CancellationToken ct)
    {
        var ids = nestIds.Distinct().ToList();
        if (ids.Count == 0) return OpenNestCutLookup.None;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(LookupBudget);
        var cut = new ConcurrentBag<Guid>();
        try
        {
            await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentLookups, CancellationToken = budget.Token },
                async (id, token) =>
                {
                    var nest = await openNest.GetNestAsync(id, token);
                    if (nest is { Deleted: false } && IsCut(nest.Status)) cut.Add(id);
                });
        }
        catch (Exception ex) when ((ex is HttpRequestException or OperationCanceledException or JsonException) && !ct.IsCancellationRequested)
        {
            return new(new HashSet<Guid>(), true);
        }
        return new(cut.ToHashSet(), false);
    }
}
