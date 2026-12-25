using BlueMail.Application.Features.Admin.Policies;
using BlueMail.MailStore;
using BlueMail.Mime;

namespace BlueMail.Application.Features.Sending;

/// <summary>What the recipient's organisation decided for mail from another organisation on this platform.</summary>
/// <param name="Refusal">The SMTP reply text when it does not take the message ("550 5.7.1 …"), else null.</param>
/// <param name="Quarantine">An inbound routing rule holds it for the organisation's administrators.</param>
/// <param name="Mailboxes">Where it goes (REDIRECT replaces, BCC adds mailboxes of that organisation).</param>
/// <param name="ExternalCopies">Archive copies (BCC) to addresses outside the platform.</param>
/// <param name="OutsideMembers">Outside members of the group it is addressed to (none when a rule sends it elsewhere, BUG-554).</param>
public sealed record OtherTenantVerdict(string? Refusal, bool Quarantine, IReadOnlyList<Guid> Mailboxes, IReadOnlyList<string> ExternalCopies,
    IReadOnlyList<string> OutsideMembers);

/// <summary>
/// Mail from one organisation to another on the same platform is delivered directly (PROMPT 2.2 step 3), not through the MX.
/// The recipient's organisation still applies what its MX would: blocked file types, its sender block list and its inbound
/// routing rules (REJECT, QUARANTINE, REDIRECT, BCC), so a sender cannot pass them by being a customer here too (BUG-262).
/// Mail inside one organisation is not inbound and gets none of these.
/// </summary>
public sealed class OtherTenantInbound(PolicyService policies, RoutingEngine routing, RecipientResolver resolver)
{
    /// <summary>Quarantine reason of a message an inbound routing rule held.</summary>
    public const string RoutingReason = Antispam.QuarantineReasons.RoutingRule;

    public async Task<OtherTenantVerdict> CheckAsync(Guid senderTenant, ResolvedRecipient r, MimeMessage parsed, Stream content, CancellationToken ct)
    {
        if (r.TenantId == senderTenant)
        {
            return new OtherTenantVerdict(null, false, r.MailboxIds, [], r.ExternalMembers ?? []);
        }

        var blocked = await policies.ListAsync(r.TenantId, null, PolicyKeys.BlockedExtensions, ct);
        if (parsed.Root.Walk().Any(p => p.FileName is not null && PolicyService.ExtensionBlocked(blocked, p.FileName)))
        {
            return Refused("554 5.7.1 Attachment type not accepted by the recipient's organisation");
        }

        var from = parsed.From.FirstOrDefault()?.Address;
        if (PolicyService.ListMatches(await policies.ListAsync(r.TenantId, null, PolicyKeys.OrgBlockList, ct), from))
        {
            return Refused("550 5.7.1 Sender blocked by the recipient's organisation");
        }

        var mailboxes = r.MailboxIds.ToList();
        var external = new List<string>();
        var members = (r.ExternalMembers ?? []).ToList();
        var quarantine = false;
        var routed = new RoutedMessage(from, [r.Address], parsed.Subject, parsed.HasFiles(content));
        foreach (var action in await routing.EvaluateAsync(r.TenantId, BlueMail.Domain.Tenants.RoutingDirection.Inbound, routed, ct))
        {
            switch (action.Type)
            {
                case "REJECT":
                    return Refused("550 5.7.1 Rejected by the recipient's organisation");
                case "QUARANTINE":
                    quarantine = true;
                    break;
                case "REDIRECT" or "BCC" when action.Address is { } target:
                    // As the MX: a target of the same organisation gets the mailbox copy, BCC outside the platform a queued copy.
                    var t = await resolver.ResolveAsync(target, content.Length, ct);
                    if (t.Status == RecipientStatus.Ok && t.TenantId == r.TenantId)
                    {
                        if (action.Type == "REDIRECT")
                        {
                            mailboxes.Clear();
                            members = [];
                        }

                        mailboxes.AddRange(t.MailboxIds.Where(mb => !mailboxes.Contains(mb)));
                        members.AddRange((t.ExternalMembers ?? []).Where(m => !members.Contains(m, StringComparer.OrdinalIgnoreCase))); // BUG-741
                    }
                    else if (action.Type == "BCC" && t.Status == RecipientStatus.NotOurDomain)
                    {
                        external.Add(target);
                    }

                    break;
            }
        }

        return new OtherTenantVerdict(null, quarantine, mailboxes, external, members);
    }

    private static OtherTenantVerdict Refused(string reply) => new(reply, false, [], [], []);
}
