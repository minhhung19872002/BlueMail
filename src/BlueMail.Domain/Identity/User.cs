using BlueMail.Domain.Common;

namespace BlueMail.Domain.Identity;

public enum UserStatus { Active, Suspended, Deleted }

/// <summary>
/// BlueMail's copy of a BlueID person (docs/13, docs/00 D38: the key is derived from BlueID's sub) with their mail settings.
/// Passwords, two-step verification and sessions are BlueID's; nothing here signs anyone in.
/// </summary>
public class User : ITenantOwned, IAuditedEntity, ISoftDeletable
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }

    /// <summary>Changes with every BlueID revocation of the person (disable, delete, password change, all sessions): open IMAP/SMTP
    /// connections and dashboard tickets bound to the old value end (docs/13 3.5).</summary>
    public string? SecurityStamp { get; set; }

    /// <summary>Primary address (local part may be non-ASCII, domain in A-label form). Unique system-wide.</summary>
    public string PrimaryEmail { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? GivenName { get; set; }
    public string? FamilyName { get; set; }
    public UserStatus Status { get; set; } = UserStatus.Active;
    public bool IsTenantAdmin { get; set; }

    /// <summary>Operators of the BlueMail service. Only users of the platform tenant may have this.</summary>
    public bool IsPlatformAdmin { get; set; }

    public string? Locale { get; set; }
    public string? TimeZone { get; set; }

    /// <summary>
    /// When the person chose language and time zone in BlueMail's settings (like Outlook's mailbox regional settings). From then on
    /// BlueID's profile values no longer replace them (BUG-107); null = follow BlueID.
    /// </summary>
    public DateTimeOffset? RegionalSettingsChosenAt { get; set; }

    /// <summary>The person's BlueID <c>sub</c> as BlueID wrote it (opaque; the key is derived from it, docs/00 D38). Null for embedded accounts.</summary>
    public string? BlueIdSub { get; set; }

    /// <summary>
    /// When a complete first round of BlueID's directory no longer listed the person (docs/13 R11): treated as deleted (the address is
    /// free) but the data stays, and the copy comes back when BlueID lists the same sub again. Null otherwise.
    /// </summary>
    public DateTimeOffset? BlueIdAbsentSince { get; set; }

    /// <summary>A directory round of BlueID has listed the person (only such people can be found absent, docs/13 R11).</summary>
    public bool BlueIdListed { get; set; }

    /// <summary>"h12" or "h23" (Intl hourCycle); null = locale default.</summary>
    public string? HourCycle { get; set; }

    /// <summary>ISO day number 1 (Monday) .. 7 (Sunday); null = locale default.</summary>
    public int? WeekStart { get; set; }

    public DateTimeOffset? LastLoginAt { get; set; }
    public Guid? OrgUnitId { get; set; }

    /// <summary>BlueID's <c>managerId</c> (a sub): the colleague BlueAdmin's leaver steps suggest for forwarding (contract 6.1).</summary>
    public string? ManagerSub { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}


public class UserAlias : TenantEntity
{
    public Guid UserId { get; set; }
    public string Email { get; set; } = "";
    public bool CanSendAs { get; set; } = true;
}

public class OrgUnit : TenantEntity
{
    public Guid? ParentId { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>Collaboration: BlueID's type COLLABORATION (contract 1.84), people who work together, with a shared mailbox of their own.</summary>
public enum GroupType { Distribution, Security, Collaboration }

public enum GroupPostPermission { Anyone, Domain, Members, Managers }

public class Group : TenantEntity
{
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public GroupType Type { get; set; } = GroupType.Distribution;
    public GroupPostPermission WhoCanPost { get; set; } = GroupPostPermission.Domain;
    public bool AllowExternal { get; set; }
    public bool Moderated { get; set; }

    /// <summary>
    /// Collaboration groups: mail to the group also goes to each member's own mailbox (Microsoft 365 "Send copies of group conversations
    /// and events to group members", P-MAIL-27). Off: it is only in the group's shared mailbox.
    /// </summary>
    public bool CopyToMembers { get; set; }

    /// <summary>The BlueID group with a mail address this group follows (docs/13 B6); its people members come from BlueID.</summary>
    public string? BlueIdGroupId { get; set; }

    /// <summary>BlueID groups nested in <see cref="BlueIdGroupId"/> (contract 8.4 members of type group): their people are members too.</summary>
    public List<string> BlueIdNestedGroups { get; set; } = [];

    /// <summary>The group's other addresses at BlueID (contract 1.44, type ALIAS): mail to them is the group's.</summary>
    public List<string> BlueIdAliases { get; set; } = [];
}

public enum GroupMemberRole { Owner, Manager, Member }

public class GroupMember : TenantEntity
{
    public Guid GroupId { get; set; }
    public Guid? UserId { get; set; }
    public string? ExternalEmail { get; set; }
    public GroupMemberRole Role { get; set; } = GroupMemberRole.Member;

    /// <summary>A member only through a BlueID group nested in this one (kept by the directory sync from transitiveMembers).</summary>
    public bool ViaNestedGroup { get; set; }
}

public class SharedMailbox : TenantEntity
{
    public string Email { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>The BlueID resource account (kind SHARED_MAILBOX) this mailbox belongs to (contract 1.19 sections 8.6, 13).</summary>
    public string? BlueIdSub { get; set; }

    /// <summary>The collaboration group whose mailbox this is (P-MAIL-27): its members, name and address are the group's.</summary>
    public Guid? GroupId { get; set; }

    /// <summary>Mail a member sends as this mailbox from their own one is also kept in its Sent (Exchange MessageCopyForSentAsEnabled).</summary>
    public bool SaveSentAs { get; set; }

    /// <summary>The same for mail sent on behalf of it (Exchange MessageCopyForSendOnBehalfEnabled).</summary>
    public bool SaveSentOnBehalf { get; set; }
}

/// <summary>What one person may do with a mailbox that is not their own (Exchange FullAccess, SendAs, GrantSendOnBehalfTo).</summary>
public interface IMailboxGrant
{
    Guid UserId { get; }
    bool CanRead { get; set; }
    bool CanSendAs { get; set; }
    bool CanSendOnBehalf { get; set; }
}

public class SharedMailboxMember : TenantEntity, IMailboxGrant
{
    public Guid SharedMailboxId { get; set; }
    public Guid UserId { get; set; }
    public bool CanRead { get; set; } = true;
    public bool CanSendAs { get; set; }
    public bool CanSendOnBehalf { get; set; }
}

/// <summary>Another person an administrator lets into someone's own mailbox (P-MAIL-19), as an assistant into their manager's.</summary>
public class MailboxDelegate : TenantEntity, IMailboxGrant
{
    /// <summary>Whose mailbox it is.</summary>
    public Guid OwnerUserId { get; set; }

    public Guid UserId { get; set; }
    public bool CanRead { get; set; }
    public bool CanSendAs { get; set; }
    public bool CanSendOnBehalf { get; set; }
}




/// <summary>Where the directory sync with BlueID stands for one tenant (docs/13 B1, contract 1.19 sections 3.4 and 8.5).</summary>
public class BlueIdSyncState : ITenantOwned
{
    public Guid TenantId { get; set; }

    /// <summary>BlueID's tenant id as BlueID wrote it.</summary>
    public string Tid { get; set; } = "";

    /// <summary>Opaque token of the last complete users delta round; null = start from the beginning.</summary>
    public string? UsersDeltaToken { get; set; }

    /// <summary>Same for groups (contract 8.5: separate tokens per kind).</summary>
    public string? GroupsDeltaToken { get; set; }

    public DateTimeOffset? LastSyncAt { get; set; }
    public string? LastError { get; set; }
}

public enum LoginProtocol { Web, Imap, Smtp }

public enum LoginResult { Success, Failure }

public class LoginEvent : TenantEntity
{
    public Guid? UserId { get; set; }
    public LoginProtocol Protocol { get; set; }
    public string? Ip { get; set; }
    public string? UserAgent { get; set; }
    public LoginResult Result { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public bool IsSuspicious { get; set; }
}
