namespace BlueMail.Application.Common;

/// <summary>
/// Fine-grained permissions "mail.admin.&lt;group&gt;.&lt;action&gt;" (PROMPT 7). Platform permissions
/// ("mail.platform.*") belong to the service owner only. New permissions are added here as features land.
/// </summary>
public static class Permissions
{
    public const string PlatformTenantsView = "mail.platform.tenants.view";
    public const string PlatformTenantsEdit = "mail.platform.tenants.edit";
    public const string AdminUsersView = "mail.admin.users.view";
    public const string AdminUsersEdit = "mail.admin.users.edit";
    public const string AdminAuditView = "mail.admin.audit.view";
    public const string AdminQuarantineView = "mail.admin.quarantine.view";
    public const string AdminQuarantineEdit = "mail.admin.quarantine.edit";
    public const string AdminSpamEdit = "mail.admin.spam.edit";
    public const string AdminPolicyEdit = "mail.admin.policy.edit";
    public const string AdminDomainsView = "mail.admin.domains.view";
    public const string AdminDomainsEdit = "mail.admin.domains.edit";
    public const string AdminGroupsEdit = "mail.admin.groups.edit";
    public const string AdminTraceView = "mail.admin.trace.view";
    public const string AdminQueueEdit = "mail.admin.queue.edit";
    public const string AdminReportsView = "mail.admin.reports.view";
    public const string AdminComplianceView = "mail.admin.compliance.view";
    public const string AdminComplianceEdit = "mail.admin.compliance.edit";
    public const string AdminMigrationEdit = "mail.admin.migration.edit";

    // BlueAdmin's product admin contract (/blueadmin/v1, docs/00 D42). Only tokens BlueID gives the admin center carry these:
    // delegated tokens with the scope mail.admin, and the admin center's own tokens (AdminCenter.Read) for status alone.
    public const string AdminCenterStatus = "mail.admin.center.status";
    public const string AdminCenterView = "mail.admin.center.view";
    public const string AdminCenterEdit = "mail.admin.center.edit";
    public const string AdminCenterAudit = "mail.admin.center.audit";

    /// <summary>Contract 9.1: notification mail from the tenant's domain; only the admin center's application token has it, never a person.</summary>
    public const string AdminCenterNotify = "mail.admin.center.notify";

    /// <summary>What an administrator gets through the admin center (BlueMail administrators and BlueID global administrators).</summary>
    public static readonly IReadOnlyList<string> AdminCenter = [AdminCenterStatus, AdminCenterView, AdminCenterEdit, AdminCenterAudit];

    public static readonly IReadOnlyList<string> Platform = [PlatformTenantsView, PlatformTenantsEdit];

    public static readonly IReadOnlyList<string> TenantAdmin =
        [
            AdminUsersView, AdminUsersEdit, AdminAuditView, AdminQuarantineView, AdminQuarantineEdit, AdminSpamEdit, AdminPolicyEdit, AdminDomainsView,
            AdminDomainsEdit, AdminGroupsEdit, AdminTraceView, AdminQueueEdit, AdminReportsView, AdminComplianceView, AdminComplianceEdit,
            AdminMigrationEdit,
        ];

    public static IReadOnlySet<string> For(bool isPlatformAdmin, bool isTenantAdmin)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (isPlatformAdmin)
        {
            set.UnionWith(Platform);
            set.UnionWith(TenantAdmin);
        }
        else if (isTenantAdmin)
        {
            set.UnionWith(TenantAdmin);
        }

        return set;
    }
}

/// <summary>The authenticated caller of a request, established by the authentication layer.</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }
    Guid UserId { get; }
    Guid TenantId { get; }
    Guid SessionId { get; }
    string Email { get; }
    bool IsPlatformAdmin { get; }
    IReadOnlySet<string> Permissions { get; }
    string? Ip { get; }
    string? UserAgent { get; }
}

public static class CurrentUserExtensions
{
    public static void Require(this ICurrentUser user, string permission)
    {
        if (!user.IsAuthenticated || !user.Permissions.Contains(permission))
        {
            throw AppException.Forbidden("permission_denied");
        }
    }
}
