using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace MaterialLedger.Web.Pages.Shared;

/// <summary>Finds typed values that could not be read, so they are reported instead of being taken as 0 or blank.</summary>
public static class PostedValues
{
    public static bool IsUnreadable(ModelStateDictionary modelState, string key) =>
        modelState.TryGetValue(key, out var entry) && entry.Errors.Count > 0;

    public static string? FirstNumberError(ModelStateDictionary modelState, string prefix, params (string Name, string Label)[] fields) =>
        fields.Where(field => IsUnreadable(modelState, prefix + field.Name))
            .Select(field => $"{field.Label} must be a number.")
            .FirstOrDefault();
}
