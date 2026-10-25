using System.Net.Http.Json;
using System.Text.Json;

namespace MaterialLedger.Web.Services;

public sealed class OpenNestClient(HttpClient client)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<OpenNestPage> QueryNestsAsync(OpenNestQuery query, CancellationToken ct)
    {
        // OpenNest.Server rejects unknown or repeated keys with 400, so only send keys it knows.
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Status)) parts.Add($"status={Uri.EscapeDataString(query.Status)}");
        if (!string.IsNullOrWhiteSpace(query.Search)) parts.Add($"search={Uri.EscapeDataString(query.Search.Trim())}");
        parts.Add("sort=dateCreated");
        parts.Add("order=desc");
        parts.Add($"offset={query.Offset}");
        parts.Add($"limit={query.Limit}");

        var page = await client.GetFromJsonAsync<NestPageWire>("api/nests/query?" + string.Join("&", parts), JsonOptions, ct)
            ?? throw new InvalidOperationException("OpenNest returned an empty nest page.");
        return new OpenNestPage
        {
            Items = page.Items.Select(ToRecord).ToList(),
            Total = page.Total,
            Offset = page.Offset,
            Limit = page.Limit,
        };
    }

    public async Task<OpenNestRecord?> GetNestAsync(Guid id, CancellationToken ct)
    {
        var record = await GetOrNullAsync<NestRecordWire>($"api/nests/{id}", ct);
        return record is null ? null : ToRecord(record);
    }

    public async Task<OpenNestSheets?> GetSheetsAsync(Guid id, CancellationToken ct)
    {
        var sheets = await GetOrNullAsync<NestSheetsWire>($"api/nests/{id}/sheets", ct);
        if (sheets is null) return null;
        // Every /sheets size is in the nest's units. An older server sends no units, and OpenNest
        // reads an absent or unknown value as inches, so only "millimeters" converts.
        var millimeters = string.Equals(sheets.Units?.Trim(), "millimeters", StringComparison.OrdinalIgnoreCase);
        decimal Size(double value) => ToInches(value, millimeters);
        return new OpenNestSheets
        {
            NestId = sheets.NestId,
            Revision = sheets.Revision,
            Units = millimeters ? "millimeters" : "inches",
            Sheets = (sheets.Sheets ?? []).Select(s => new OpenNestSheetSize
            {
                Width = Size(s.Width),
                Length = Size(s.Length),
                Quantity = s.Quantity,
            }).ToList(),
            Parts = (sheets.Parts ?? []).Select(p => new OpenNestPartCount { Name = p.Name, Required = p.Required, Nested = p.Nested }).ToList(),
            Plates = (sheets.Plates ?? []).Select(p => new OpenNestPlate
            {
                Index = p.Index,
                Width = Size(p.Width),
                Length = Size(p.Length),
                Quantity = p.Quantity,
                StockItemCodes = (p.StockItemCodes ?? []).Select(code => string.IsNullOrWhiteSpace(code) ? null : code.Trim()).ToList(),
                ExpectedRemnant = ToRemnant(p.ExpectedRemnant, millimeters),
            }).ToList(),
        };
    }

    private async Task<T?> GetOrNullAsync<T>(string path, CancellationToken ct) where T : class
    {
        using var response = await client.GetAsync(path, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct);
    }

    // Sizes match inventory by exact equality against decimal(10,3) columns, thickness against
    // MaterialSpec's decimal(9,4); round here (after any unit conversion) so float noise from
    // OpenNest never breaks a match.
    private static decimal ToInches(double value, bool millimeters) =>
        Math.Round(millimeters ? (decimal)value / 25.4m : (decimal)value, 3, MidpointRounding.AwayFromZero);

    // A drop that rounds to nothing in inches is no drop: a zero size would fail the hold batch.
    private static OpenNestExpectedRemnant? ToRemnant(ExpectedRemnantWire? remnant, bool millimeters)
    {
        if (remnant is null) return null;
        var width = ToInches(remnant.Width, millimeters);
        var length = ToInches(remnant.Length, millimeters);
        return width > 0 && length > 0
            ? new OpenNestExpectedRemnant { Width = Math.Min(width, length), Length = Math.Max(width, length), Source = remnant.Source }
            : null;
    }

    private static decimal RoundThickness(double value) => Math.Round((decimal)value, 4, MidpointRounding.AwayFromZero);

    private static OpenNestRecord ToRecord(NestRecordWire r) => new()
    {
        Id = r.Id,
        Revision = r.Revision,
        Deleted = r.Deleted,
        Name = r.Name,
        Customer = r.Customer,
        DateCreated = r.DateCreated,
        DateModified = r.DateModified,
        Material = r.Material,
        MaterialGrade = r.MaterialGrade,
        Thickness = RoundThickness(r.Thickness),
        Units = OpenNestUnits.Normalize(r.Units),
        Status = r.Status,
        PlateCount = r.PlateCount,
        PartCount = r.PartCount,
        Comments = r.Comments,
        MadeBy = r.MadeBy,
        FileSize = r.FileSize,
        SavedAt = r.SavedAt,
    };

    // Wire shapes mirror OpenNest.Data (camelCase JSON, status as a camelCase string).
    private sealed class NestPageWire
    {
        public List<NestRecordWire> Items { get; init; } = [];
        public int Total { get; init; }
        public int Offset { get; init; }
        public int Limit { get; init; }
    }

    private sealed class NestRecordWire
    {
        public Guid Id { get; init; }
        public int Revision { get; init; }
        public bool Deleted { get; init; }
        public string? Name { get; init; }
        public string? Customer { get; init; }
        public DateTime DateCreated { get; init; }
        public DateTime DateModified { get; init; }
        public string? Material { get; init; }
        public string? MaterialGrade { get; init; }
        public double Thickness { get; init; }
        public string? Units { get; init; }
        public string? Status { get; init; }
        public int PlateCount { get; init; }
        public int PartCount { get; init; }
        public string? Comments { get; init; }
        public string? MadeBy { get; init; }
        public long FileSize { get; init; }
        public DateTime SavedAt { get; init; }
    }

    private sealed class NestSheetsWire
    {
        public Guid NestId { get; init; }
        public int Revision { get; init; }
        public string? Units { get; init; }
        public List<SheetSizeWire>? Sheets { get; init; } = [];
        public List<PartCountWire>? Parts { get; init; } = [];
        public List<PlateWire>? Plates { get; init; } = [];
    }

    private sealed class SheetSizeWire { public double Width { get; init; } public double Length { get; init; } public int Quantity { get; init; } }
    private sealed class PartCountWire { public string? Name { get; init; } public int Required { get; init; } public int Nested { get; init; } }

    private sealed class PlateWire
    {
        public int Index { get; init; }
        public double Width { get; init; }
        public double Length { get; init; }
        public int Quantity { get; init; }
        public List<string?>? StockItemCodes { get; init; } = [];
        public ExpectedRemnantWire? ExpectedRemnant { get; init; }
    }

    private sealed class ExpectedRemnantWire { public double Width { get; init; } public double Length { get; init; } public string? Source { get; init; } }
}

public sealed record OpenNestQuery(string? Status, string? Search, int Offset = 0, int Limit = 100);

public sealed class OpenNestPage
{
    public IReadOnlyList<OpenNestRecord> Items { get; init; } = [];
    public int Total { get; init; }
    public int Offset { get; init; }
    public int Limit { get; init; }
}

/// <summary>OpenNest unit names and the thickness conversion every nest page shares.</summary>
public static class OpenNestUnits
{
    public const string Millimeters = "millimeters";
    public const string Inches = "inches";

    /// <summary>"millimeters" or "inches"; null when OpenNest sent none.</summary>
    public static string? Normalize(string? units) =>
        string.IsNullOrWhiteSpace(units) ? null
        : string.Equals(units.Trim(), Millimeters, StringComparison.OrdinalIgnoreCase) ? Millimeters
        : Inches;

    // Thickness keys mappings against MaterialSpec's decimal(9,4): round after converting.
    public static decimal ThicknessToInches(decimal thickness, string? units) =>
        string.Equals(units, Millimeters, StringComparison.Ordinal)
            ? Math.Round(thickness / 25.4m, 4, MidpointRounding.AwayFromZero)
            : thickness;
}

public sealed class OpenNestRecord
{
    public Guid Id { get; init; }
    public int Revision { get; init; }
    public bool Deleted { get; init; }
    public string? Name { get; init; }
    public string? Customer { get; init; }
    public DateTime DateCreated { get; init; }
    public DateTime DateModified { get; init; }
    public string? Material { get; init; }
    public string? MaterialGrade { get; init; }
    /// <summary>OpenNest's header thickness, in the nest's own units (<see cref="Units"/>).</summary>
    public decimal Thickness { get; init; }

    /// <summary>
    /// "millimeters" or "inches" as OpenNest.Server reports the nest's units; null from a server
    /// that predates them, when only <c>/sheets</c> can say.
    /// </summary>
    public string? Units { get; init; }

    /// <summary><see cref="Thickness"/> in inches; a record without units counts as inches, as OpenNest reads it.</summary>
    public decimal ThicknessIn => OpenNestUnits.ThicknessToInches(Thickness, Units);

    // draft | quote | toBeCut | hasBeenCut; kept as text so a status added later still renders.
    public string? Status { get; init; }
    public int PlateCount { get; init; }
    public int PartCount { get; init; }
    public string? Comments { get; init; }
    public string? MadeBy { get; init; }
    public long FileSize { get; init; }
    public DateTime SavedAt { get; init; }
}

public sealed class OpenNestSheets
{
    public Guid NestId { get; init; }
    public int Revision { get; init; }
    /// <summary>The nest's units as OpenNest reported them; every size here is already in inches.</summary>
    public string Units { get; init; } = "inches";
    public IReadOnlyList<OpenNestSheetSize> Sheets { get; init; } = [];
    public IReadOnlyList<OpenNestPartCount> Parts { get; init; } = [];
    /// <summary>One entry per plate in nest order; empty from an OpenNest.Server that predates plates.</summary>
    public IReadOnlyList<OpenNestPlate> Plates { get; init; } = [];
}

/// <summary>
/// One plate of the nest, cut <see cref="Quantity"/> times, with <see cref="Width"/> the shorter side.
/// <see cref="StockItemCodes"/> entry i is the ledger item code physical sheet i was nested on
/// (null when blank); sheets past its end are uncoded, and a bundle repeats its code.
/// </summary>
public sealed class OpenNestPlate
{
    public int Index { get; init; }
    public decimal Width { get; init; }
    public decimal Length { get; init; }
    public int Quantity { get; init; }
    public IReadOnlyList<string?> StockItemCodes { get; init; } = [];
    public OpenNestExpectedRemnant? ExpectedRemnant { get; init; }
}

/// <summary>The rectangular drop each sheet of a plate is expected to leave, in inches, <see cref="Width"/> the shorter side.</summary>
public sealed class OpenNestExpectedRemnant
{
    public decimal Width { get; init; }
    public decimal Length { get; init; }
    /// <summary><c>cutoff</c> or <c>offcut</c>, as OpenNest reported it.</summary>
    public string? Source { get; init; }
}

/// <summary>A sheet size the nest needs, with <see cref="Width"/> the shorter side.</summary>
public sealed class OpenNestSheetSize
{
    public decimal Width { get; init; }
    public decimal Length { get; init; }
    public int Quantity { get; init; }
}

public sealed class OpenNestPartCount
{
    public string? Name { get; init; }
    public int Required { get; init; }
    public int Nested { get; init; }
}
