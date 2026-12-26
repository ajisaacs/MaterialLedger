using MaterialLedger.Data.Models;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace MaterialLedger.Web.Pages.Shared;

/// <summary>Slots for a select, grouped by the rack they are in. Expects <see cref="ActiveMaterialSlotQuery"/> order.</summary>
public static class SlotOptions
{
    public static List<SelectListItem> Create(IEnumerable<InventoryLocation> slots) => slots
        .GroupBy(x => x.ParentInventoryLocationId)
        .SelectMany(rack =>
        {
            var group = new SelectListGroup { Name = rack.First().ParentInventoryLocation?.DisplayName };
            return rack.Select(x => new SelectListItem(x.LocationCode, x.InventoryLocationId.ToString()) { Group = group });
        })
        .ToList();

    /// <summary>Keeps a slot that is already chosen (planned earlier, or linked to) selectable when it is not in the usual list.</summary>
    public static List<SelectListItem> Including(List<SelectListItem> options, long? locationId, string? locationCode) =>
        locationId is null || locationCode is null || options.Any(x => x.Value == locationId.ToString())
            ? options
            : [new SelectListItem(locationCode, locationId.ToString()), .. options];
}
