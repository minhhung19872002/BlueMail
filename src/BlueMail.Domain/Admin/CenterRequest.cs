using BlueMail.Domain.Common;

namespace BlueMail.Domain.Admin;

/// <summary>
/// A request of BlueAdmin's admin center that must not run twice (contract 6.2 <c>requestId</c>, docs/00 D42) and, when a step runs on,
/// the operation BlueAdmin follows (contract 8). Kept 7 days.
/// </summary>
public class CenterRequest : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }

    /// <summary>BlueAdmin's idempotency key; unique per tenant.</summary>
    public Guid RequestId { get; set; }

    public string Kind { get; set; } = "";
    public Guid? SubjectUserId { get; set; }
    public Guid? RequestedBy { get; set; }

    /// <summary>JSON: the step results as answered.</summary>
    public string Results { get; set; } = "[]";

    /// <summary>The mailbox export a running step waits for.</summary>
    public Guid? ExportId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
