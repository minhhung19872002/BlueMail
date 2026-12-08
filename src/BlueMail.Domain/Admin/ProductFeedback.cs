using BlueMail.Domain.Common;

namespace BlueMail.Domain.Admin;

/// <summary>
/// Feedback a person sent from the web app to their organisation's administrators (BlueAdmin contract 11.1, P-MAIL-17, docs/00 D47).
/// <see cref="UserId"/> is kept only when the person allowed the administrators to contact them; otherwise nothing in the row leads
/// back to them (the row has no created/updated stamps for that reason).
/// </summary>
public class ProductFeedback : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }

    /// <summary>PRAISE, PROBLEM or SUGGESTION.</summary>
    public string Kind { get; set; } = "";

    /// <summary>1-5, or null when the person gave none.</summary>
    public int? Rating { get; set; }

    public string Text { get; set; } = "";

    /// <summary>The part of BlueMail it is about (one of <c>FeedbackAreas.All</c>).</summary>
    public string Area { get; set; } = "";

    /// <summary>web, desktop, android or ios.</summary>
    public string Platform { get; set; } = "";

    public string? AppVersion { get; set; }
    public bool ContactAllowed { get; set; }

    /// <summary>The sender, only when <see cref="ContactAllowed"/>.</summary>
    public Guid? UserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
