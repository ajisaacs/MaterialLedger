using MaterialLedger.Data.Vendors;
using Microsoft.EntityFrameworkCore;

namespace MaterialLedger.Web.Pages.Vendors;

public class VendorInput
{
    public string Name { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public CreateVendorRequest ToCreate(ContactInput firstContact) => new(Name, Notes, firstContact.ToRequest());
    public UpdateVendorRequest ToUpdate(bool active) => new(Name, Notes, active);
}

public class ContactInput
{
    public string? Name { get; set; }
    public string? Role { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public VendorContactRequest ToRequest() => new(Name, Role, Email, Phone);
}

public static class VendorErrors
{
    /// <summary>The service's message without .NET's parameter suffix; a database error never shows its raw text.</summary>
    public static string Message(Exception ex)
    {
        // EF wraps a deadlock, such as two people adding the same name at once, in an InvalidOperationException.
        if (ex is DbUpdateException || ex.InnerException is not null) return "This was not saved because someone else was saving at the same time. Try again.";
        var suffix = ex is ArgumentException ? ex.Message.LastIndexOf(" (Parameter '", StringComparison.Ordinal) : -1;
        return suffix > 0 ? ex.Message[..suffix] : ex.Message;
    }
}
