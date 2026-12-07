using BlueMail.Domain.Common;

namespace BlueMail.Domain.Identity;

/// <summary>
/// An organisation mail contact (Microsoft 365 admin center "Users › Contacts", Exchange mail contact): someone outside the
/// organisation with an outside address, shown in the organisation's address book unless hidden. Managed from BlueAdmin
/// (docs/15 P-MAIL-12). Mail to it goes out like any outside address; nothing is delivered here.
/// </summary>
public class OrgContact : TenantEntity
{
    public string DisplayName { get; set; } = "";

    /// <summary>Lower case, domain in A-label form; unique in the tenant, never one of the tenant's own domains.</summary>
    public string Email { get; set; } = "";

    public string? GivenName { get; set; }
    public string? FamilyName { get; set; }
    public string? Company { get; set; }
    public string? JobTitle { get; set; }
    public string? Phone { get; set; }
    public bool HiddenFromDirectory { get; set; }
}
