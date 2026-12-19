namespace BlueMail.Application.Features.Antispam;

/// <summary>Why a message waits in the administrators' quarantine (shown as is in the admin console).</summary>
public static class QuarantineReasons
{
    public const string SpamScore = "spam_score";
    public const string SuspiciousAttachment = "suspicious_attachment";
    public const string RoutingRule = "routing_rule";

    /// <summary>
    /// The MX's choice: an administrator's inbound routing rule (REJECT or QUARANTINE) names itself; it was filed as a
    /// suspicious attachment (BUG-263), so an administrator could release it thinking the file was the reason.
    /// </summary>
    public static string Of(bool byRoutingRule, bool spamReject, bool onlyModeration) =>
        byRoutingRule ? RoutingRule
        : spamReject ? SpamScore
        : onlyModeration ? Admin.Directory.GroupPosting.ModerationReason
        : SuspiciousAttachment;
}
