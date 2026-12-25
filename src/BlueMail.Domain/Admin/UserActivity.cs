using BlueMail.Domain.Common;

namespace BlueMail.Domain.Admin;

/// <summary>
/// A day (UTC) on which a person used their mail: the web app, a mail program (IMAP) or sending (SMTP). One row per person and
/// day, for usage reports (BlueAdmin contract 10 activeUsers, docs/00 D42). Nothing about what they did.
/// </summary>
public class UserActivityDay : ITenantOwned
{
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public DateOnly Day { get; set; }

    // With what (report emailApps, P-MAIL-24). None of them: a day from before this was kept.
    public bool Web { get; set; }
    public bool Imap { get; set; }
    public bool Smtp { get; set; }
}
