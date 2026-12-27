using BlueMail.Domain.Common;

namespace BlueMail.Domain.Admin;

/// <summary>
/// One answer to "would you recommend BlueMail?" (BlueAdmin contract 10.5, P-MAIL-28). It names nobody, and says only the day: the time
/// next to <see cref="SurveyPrompt"/> would lead back to the person.
/// </summary>
public class SurveyAnswer : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public DateOnly Day { get; set; }

    /// <summary>0-10.</summary>
    public int Score { get; set; }
}

/// <summary>When someone was last asked, so nobody is asked twice in 90 days; never what they answered.</summary>
public class SurveyPrompt : ITenantOwned
{
    public Guid UserId { get; set; }
    public Guid TenantId { get; set; }
    public DateTimeOffset AskedAt { get; set; }

    /// <summary>The question was answered: a second answer to it is not counted.</summary>
    public bool Answered { get; set; }
}
