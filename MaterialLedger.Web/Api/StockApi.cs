using System.Globalization;
using MaterialLedger.Data.Inventory;
using MaterialLedger.Data.Materials;
using MaterialLedger.Data.Reservations;

namespace MaterialLedger.Web.Api;

/// <summary>
/// Read-only JSON API for other shop programs. Every endpoint needs an API key
/// (<see cref="ApiKeyAuthenticationHandler"/>) and only reads, so the app's SQL login needs
/// nothing beyond the SELECT grants the inventory pages already use.
/// </summary>
public static class StockApi
{
    public static void MapStockApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(ApiKeyAuthenticationHandler.PolicyName);

        // GET /api/stock?family=Steel&grade=A36&finish=&thicknessIn=0.25
        api.MapGet("/stock", async (string? family, string? grade, string? finish, string? thicknessIn,
            NestingStockQueryService stock, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(family))
                return Results.BadRequest(new { message = "family is required." });
            if (!decimal.TryParse(thicknessIn, NumberStyles.Number, CultureInfo.InvariantCulture, out var thickness) || thickness <= 0)
                return Results.BadRequest(new { message = "thicknessIn must be a positive number of inches." });

            var result = await stock.GetAsync(new NestingStockQuery(family, grade, finish, thickness), cancellationToken);
            return Results.Ok(new StockResponse(
                result.Specs.Select(s => new StockSpecDto(s.MaterialSpecId, s.DisplayName, s.ThicknessIn, s.GaugeLabel)).ToList(),
                result.Items.Select(i => new StockItemDto(
                    i.ItemCode,
                    i.MaterialSpecId,
                    i.Kind.ToString(),
                    i.WidthIn,
                    i.LengthIn,
                    i.AvailableQuantity,
                    i.Shape.ToString(),
                    i.LocationCode,
                    i.LocationName,
                    i.ParentLocationCode,
                    i.CostPerUnit,
                    i.LastObservedAtUtc)).ToList()));
        });

        // GET /api/stock/opennest?material=Steel&grade=HR&thicknessIn=0.0598
        // OpenNest sends its own names; its acceptance rule (and any exact mapping) picks the catalog materials.
        api.MapGet("/stock/opennest", async (string? material, string? grade, string? thicknessIn,
            OpenNestAcceptanceRuleService rules, NestingStockQueryService stock, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(material))
                return Results.BadRequest(new { message = "material is required." });
            if (!decimal.TryParse(thicknessIn, NumberStyles.Number, CultureInfo.InvariantCulture, out var thickness) || thickness <= 0)
                return Results.BadRequest(new { message = "thicknessIn must be a positive number of inches." });

            var acceptance = await rules.ResolveAsync(material, grade, thickness, cancellationToken);
            if (!acceptance.Mapped)
                return Results.Ok(new OpenNestStockResponse(false, [], []));

            var ranks = acceptance.Specs.ToDictionary(s => s.MaterialSpecId, s => s.Rank);
            var result = await stock.GetByMaterialSpecIdsAsync(acceptance.Specs.Select(s => s.MaterialSpecId).ToList(), cancellationToken);
            return Results.Ok(new OpenNestStockResponse(true,
                result.Specs.Select(s => new OpenNestStockSpecDto(
                    s.MaterialSpecId, s.DisplayName, s.ThicknessIn, s.GaugeLabel,
                    ranks[s.MaterialSpecId], s.MaterialFamily, s.Grade, s.Finish)).ToList(),
                // Items come back by location then item code; a stable sort by rank keeps that within a rank.
                result.Items.OrderBy(i => ranks[i.MaterialSpecId]).Select(i => new OpenNestStockItemDto(
                    i.ItemCode,
                    i.MaterialSpecId,
                    ranks[i.MaterialSpecId],
                    i.Kind.ToString(),
                    i.WidthIn,
                    i.LengthIn,
                    i.AvailableQuantity,
                    i.Shape.ToString(),
                    i.LocationCode,
                    i.LocationName,
                    i.ParentLocationCode,
                    i.CostPerUnit,
                    i.LastObservedAtUtc)).ToList()));
        });

        // GET /api/stock/holds?openNestNestId=4f7c2a1e-0b9d-4e55-8a6f-1c2d3e4f5a6b
        api.MapGet("/stock/holds", async (string? openNestNestId, NestHoldQueryService holds, CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(openNestNestId, out var nestId) || nestId == Guid.Empty)
                return Results.BadRequest(new { message = "openNestNestId must be a nest GUID." });

            var result = await holds.GetAsync(nestId, cancellationToken);
            return Results.Ok(new NestHoldsResponse(nestId, result.Select(h => new NestHoldDto(
                h.MaterialReservationId,
                h.ItemCode,
                h.WidthIn,
                h.LengthIn,
                h.Status.ToString(),
                h.LocationCode,
                h.CreatedAtUtc)).ToList()));
        });
    }

    /// <summary><see cref="Specs"/> lists the catalog matches even when nothing is in stock, so a
    /// caller can tell "no such material" from "none on the rack".</summary>
    public sealed record StockResponse(IReadOnlyList<StockSpecDto> Specs, IReadOnlyList<StockItemDto> Items);

    /// <summary>
    /// <see cref="Mapped"/> is true when OpenNest's material has an acceptance rule or exact mapping, even
    /// with nothing in stock; false comes with empty lists. Specs and items are the <see cref="StockResponse"/>
    /// shapes plus <c>rank</c> (0 exact mapping, then the rule's order), sorted by rank.
    /// </summary>
    public sealed record OpenNestStockResponse(bool Mapped, IReadOnlyList<OpenNestStockSpecDto> Specs, IReadOnlyList<OpenNestStockItemDto> Items);

    public sealed record OpenNestStockSpecDto(
        long MaterialSpecId,
        string DisplayName,
        decimal ThicknessIn,
        string? GaugeLabel,
        int Rank,
        string MaterialFamily,
        string? Grade,
        string? Finish);

    /// <summary><see cref="StockItemDto"/> plus the <see cref="Rank"/> of its spec.</summary>
    public sealed record OpenNestStockItemDto(
        string ItemCode,
        long MaterialSpecId,
        int Rank,
        string Kind,
        decimal WidthIn,
        decimal LengthIn,
        int Quantity,
        string Shape,
        string LocationCode,
        string LocationName,
        string? ParentLocationCode,
        decimal? CostPerUnit,
        DateTime LastObservedAtUtc);

    /// <summary>Every hold for the nest in every status, oldest first; empty when there are none.</summary>
    public sealed record NestHoldsResponse(Guid OpenNestNestId, IReadOnlyList<NestHoldDto> Holds);

    /// <summary>Width is the short side of the item's usable size. <see cref="Status"/> is a <c>ReservationStatus</c> name.</summary>
    public sealed record NestHoldDto(
        long MaterialReservationId,
        string ItemCode,
        decimal WidthIn,
        decimal LengthIn,
        string Status,
        string LocationCode,
        DateTime CreatedAtUtc);

    public sealed record StockSpecDto(long MaterialSpecId, string DisplayName, decimal ThicknessIn, string? GaugeLabel);

    /// <summary>Width is the short side. <see cref="Quantity"/> is what is free after active reservations.</summary>
    public sealed record StockItemDto(
        string ItemCode,
        long MaterialSpecId,
        string Kind,
        decimal WidthIn,
        decimal LengthIn,
        int Quantity,
        string Shape,
        string LocationCode,
        string LocationName,
        string? ParentLocationCode,
        decimal? CostPerUnit,
        DateTime LastObservedAtUtc);
}
