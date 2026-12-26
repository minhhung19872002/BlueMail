using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using BlueMail.Antispam;
using BlueMail.Application.Features.Rules;
using BlueMail.Application.Features.Sending;
using BlueMail.Auth;
using BlueMail.Dkim;
using BlueMail.Dns;
using BlueMail.Domain.Admin;
using BlueMail.Domain.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Mime;
using BlueMail.Protocols.Smtp;
using BlueMail.Scanner;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BlueMail.Mx;

public sealed record MxOptions
{
    public required string Hostname { get; init; }

    /// <summary>authserv-id of Authentication-Results; headers with this id coming from outside are not trusted (RFC 8601 5; see OnMessageAsync).</summary>
    public string AuthServId => Hostname;

    public long MaxMessageBytes { get; init; } = 50L * 1024 * 1024;
    public int MaxRecipients { get; init; } = 100;

    /// <summary>Address registered with mailbox providers' feedback loops (ARF complaints, RFC 6449); env BM_FEEDBACK_ADDRESS.</summary>
    public string? FeedbackAddress { get; init; }

    /// <summary>
    /// Addresses the DNS records ask other systems to send aggregate reports to (DMARC rua dmarc-reports@platform,
    /// TLS-RPT tls-reports@platform; DomainRecordPlanner). Their mail is read into reports, not stored as mail.
    /// </summary>
    public IReadOnlySet<string> ReportAddresses { get; init; } = new HashSet<string>();
}

/// <summary>
/// Inbound business rules (PROMPT 2.1): recipients checked at RCPT, SPF at MAIL FROM, and at end of DATA:
/// DKIM, ARC, DMARC, scanner; DMARC p=reject and malware are refused in-session (never accept-then-bounce);
/// the message is durably stored for every recipient before 250 is sent; every recipient is logged in admin.mail_log.
/// One instance per connection.
/// </summary>
public sealed class MxHandler(
    IServiceScopeFactory scopes,
    DnsClient dns,
    IFileScanner scanner,
    MxOptions options,
    ILogger<MxHandler> log) : ISmtpHandler
{
    private readonly Dictionary<string, ResolvedRecipient> _recipients = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Bounces to our SRS addresses (rcpt -> original sender, tenant), relayed back (PROMPT 6.8).</summary>
    private readonly Dictionary<string, (string Original, Guid Tenant)> _srsBounces = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Late bounces / complaints: VERP return paths (-> queued message) and the feedback-loop address (null).</summary>
    private readonly Dictionary<string, Application.Features.Sending.VerpTarget?> _feedback = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reports = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per-recipient size limit from the tenant policy (checked again on the real size after DATA).</summary>
    private readonly Dictionary<string, long> _maxBytes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Group recipients whose message waits for a moderator (held in quarantine).</summary>
    private readonly HashSet<string> _moderated = new(StringComparer.OrdinalIgnoreCase);

    // Groups whose posting rules let the envelope sender in while that sender was not authenticated (no SPF pass): decided
    // again after DATA with an identity that is (BUG-190).
    private readonly Dictionary<string, (Guid Tenant, Guid Group)> _postingUnverified = new(StringComparer.OrdinalIgnoreCase);
    private string? _ptr;
    private SpfOutcome? _spf;

    public string? RemoteHost => _ptr;

    public async ValueTask<SmtpReply?> OnConnectAsync(SmtpEnvelope session, CancellationToken ct)
    {
        try
        {
            // Forward-confirmed reverse DNS (FCrDNS): the PTR name must resolve back to the address.
            var (status, names) = await dns.LookupPtrAsync(session.RemoteAddress, ct);
            if (status == DnsStatus.Ok && names.Count > 0)
            {
                var name = names[0].TrimEnd('.');
                var (s2, addrs) = await dns.LookupAddressesAsync(name, session.RemoteAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6, ct);
                _ptr = s2 == DnsStatus.Ok && addrs.Contains(session.RemoteAddress) ? name : null;
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.Net.Sockets.SocketException)
        {
            log.LogDebug(ex, "PTR lookup failed for {Ip}", session.RemoteAddress);
        }

        return null;
    }

    public async ValueTask<SmtpReply?> OnMailFromAsync(SmtpEnvelope session, SmtpPath from, CancellationToken ct)
    {
        _recipients.Clear();
        _srsBounces.Clear();
        _feedback.Clear();
        _reports.Clear();
        _maxBytes.Clear();
        _moderated.Clear();
        _postingUnverified.Clear();
        var spf = new SpfEvaluator(new DnsClientSpfDns(dns));
        _spf = await spf.CheckAsync(session.RemoteAddress, from.Address, session.Helo, ct);
        if (_spf.Result == SpfResult.Fail)
        {
            // SPF -all alone is not a rejection reason: DMARC decides at end of data (a DKIM pass can still align).
            log.LogInformation("SPF fail for {From} from {Ip}", from.Address, session.RemoteAddress);
        }

        return null;
    }

    public async ValueTask<SmtpReply?> OnRecipientAsync(SmtpEnvelope session, SmtpPath recipient, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        if (options.ReportAddresses.Contains(recipient.Address))
        {
            _reports.Add(recipient.Address);
            return null;
        }

        if (options.FeedbackAddress is { } fbl && recipient.Address.Equals(fbl, StringComparison.OrdinalIgnoreCase))
        {
            _feedback[recipient.Address] = null;
            return null;
        }

        if (Application.Features.Sending.Verp.IsVerp(recipient.Address))
        {
            // Return path of our outgoing mail: only addresses we made (valid MAC) are accepted.
            var queued = scope.ServiceProvider.GetRequiredService<Application.Features.Sending.Verp>().DecodeTarget(recipient.Address);
            if (queued is not null)
            {
                _feedback[recipient.Address] = queued;
                return null;
            }

            return new SmtpReply(550, "5.1.1", "No such user here");
        }

        var resolver = scope.ServiceProvider.GetRequiredService<RecipientResolver>();
        var r = await resolver.ResolveAsync(recipient.Address, session.DeclaredSize ?? 0, ct);
        if (r.Status == RecipientStatus.Unknown && Application.Features.Rules.Srs.IsSrs(recipient.Address))
        {
            // A bounce for mail we forwarded: valid hash and age, and only from the null sender (no relaying through SRS).
            var original = scope.ServiceProvider.GetRequiredService<Application.Features.Rules.Srs>().Reverse(recipient.Address);
            if (original is not null && session.From is { IsNull: true })
            {
                _srsBounces[recipient.Address] = (original, r.TenantId);
                return null;
            }

            var refused = new SmtpReply(550, "5.1.1", "No such user here");
            await LogAsync(scope, session, r.TenantId, recipient.Address, null, 0, MailLogStatus.Rejected, refused, null, new { srs = original is null ? "invalid" : "not a bounce" }, ct);
            return refused;
        }

        SmtpReply? reply = r.Status switch
        {
            RecipientStatus.Ok => null,
            RecipientStatus.NotOurDomain => new SmtpReply(550, "5.7.1", "Relaying denied"),
            RecipientStatus.Unknown => new SmtpReply(550, "5.1.1", "No such user here"),
            RecipientStatus.TenantSuspended => r.Kind == "temporary" ? new SmtpReply(450, "4.2.1", "Mailbox temporarily disabled") : new SmtpReply(550, "5.2.1", "Mailbox disabled"),
            RecipientStatus.OverQuota => new SmtpReply(452, "4.2.2", "Mailbox full"),
            RecipientStatus.MailboxDisabled => new SmtpReply(550, "5.2.1", "Mailbox disabled"),
            RecipientStatus.NotYetProvisioned => new SmtpReply(450, "4.2.1", "Mailbox not ready, try again later"),
            _ => SmtpReply.TemporaryFailure,
        };
        if (reply is null && r.Status == RecipientStatus.Ok)
        {
            // Organisation policies (PROMPT 7.4): message size limit and blocked senders, refused at RCPT.
            var policies = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Policies.PolicyService>();
            var maxMb = await policies.IntAsync(r.TenantId, null, BlueMail.Application.Features.Admin.Policies.PolicyKeys.MaxMessageSizeMb, ct);
            if (maxMb > 0 && session.DeclaredSize is { } declared && declared > maxMb * 1024L * 1024)
            {
                reply = new SmtpReply(552, "5.3.4", "Message too big for this recipient");
            }
            else if (session.From is { IsNull: false } sender
                     && BlueMail.Application.Features.Admin.Policies.PolicyService.ListMatches(await policies.ListAsync(r.TenantId, null, BlueMail.Application.Features.Admin.Policies.PolicyKeys.OrgBlockList, ct), sender.Address))
            {
                reply = new SmtpReply(550, "5.7.1", "Sender blocked by the recipient's organisation");
            }
            else
            {
                _maxBytes[recipient.Address] = maxMb * 1024L * 1024;
            }
        }

        if (reply is null && r is { Status: RecipientStatus.Ok, GroupId: { } groupId })
        {
            // Who may post to the group, and moderation (PROMPT 7.3).
            var posting = await scope.ServiceProvider.GetRequiredService<Application.Features.Admin.Directory.GroupPosting>()
                .CheckAsync(r.TenantId, groupId, session.From is { IsNull: false } gf ? gf.Address : null, ct);
            if (posting == Application.Features.Admin.Directory.PostingDecision.Refuse)
            {
                reply = new SmtpReply(550, "5.7.1", "You are not allowed to post to this group");
            }
            else if (posting == Application.Features.Admin.Directory.PostingDecision.Moderate)
            {
                _moderated.Add(recipient.Address);
            }

            if (reply is null && _spf?.Result != SpfResult.Pass && session.From is { IsNull: false })
            {
                // Anyone can write any MAIL FROM: an address the rules let in counts only once it is authenticated (BUG-190).
                _postingUnverified[recipient.Address] = (r.TenantId, groupId);
            }
        }

        if (reply is null && r.Status == RecipientStatus.Ok)
        {
            // Greylisting (optional per tenant, off by default): an unknown (network, sender, recipient) retries later.
            var settings = await scope.ServiceProvider.GetRequiredService<MxSpamFilter>().SettingsAsync(r.TenantId, ct);
            if (settings.Greylisting && !await scope.ServiceProvider.GetRequiredService<Application.Features.Antispam.Greylisting>()
                    .PassAsync(r.TenantId, session.RemoteAddress, session.From?.Address ?? "", recipient.Address, ct))
            {
                reply = new SmtpReply(451, "4.7.1", "Greylisted, please try again in a few minutes");
            }
        }

        if (reply is null)
        {
            _recipients[recipient.Address] = r;
        }
        else
        {
            await LogAsync(scope, session, r.TenantId, recipient.Address, null, 0, MailLogStatus.Rejected, reply, null, null, ct);
        }

        return reply;
    }

    public async ValueTask<SmtpReply> OnMessageAsync(SmtpEnvelope session, Stream message, CancellationToken ct)
    {
        // The delivery holds the message (and parts of it) in memory: twice its size, within the process's budget (BUG-272).
        using var memory = await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(message.Length * 2, ct);
        using var scope = scopes.CreateScope();
        var spf = _spf ?? new SpfOutcome(SpfResult.None, session.Helo);
        MimeMessage parsed;
        IReadOnlyList<DkimResult> dkim;
        ArcResult arc;
        try
        {
            message.Position = 0;
            parsed = MimeMessage.Parse(message);

            // Inside the try: a header block too large for the signature checks is refused, not a dropped connection (BUG-450).
            var keys = new DnsDkimKeyResolver(dns);
            dkim = await new DkimVerifier(keys).VerifyAsync(message, ct);
            arc = await new ArcVerifier(keys).VerifyAsync(message, ct);
        }
        catch (InvalidDataException ex)
        {
            var bad = new SmtpReply(554, "5.6.0", "Message could not be parsed");
            await LogAllAsync(scope, session, null, message.Length, MailLogStatus.Rejected, bad, null, new { error = ex.Message }, ct);
            return bad;
        }

        if (Application.Features.Rules.MailboxRules.TooManyHops(parsed))
        {
            // A loop (BUG-252): refused for good, so the sender's server gives up instead of passing it round again.
            var loop = new SmtpReply(554, "5.4.6", "Too many hops, mail loop");
            await LogAllAsync(scope, session, null, message.Length, MailLogStatus.Rejected, loop, null, new { hops = parsed.Headers.All("Received").Count() }, ct);
            return loop;
        }

        var fromDomain = parsed.SingleFrom is { } author && author.Address.Contains('@', StringComparison.Ordinal)
            ? author.Address[(author.Address.LastIndexOf('@') + 1)..].ToLowerInvariant()
            : null;
        var mailFromDomain = session.From is { IsNull: false } f ? f.Domain : session.Helo;
        var dmarc = await new DmarcEvaluator(dns).EvaluateAsync(fromDomain, spf, mailFromDomain, dkim, ct);
        try
        {
            // Counted for the From domain's aggregate report (RFC 7489 7.2), rejected messages included.
            await DmarcTally.RecordAsync(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>(), DateOnly.FromDateTime(DateTime.UtcNow), dmarc,
                MxSpamFilter.Normalize(session.RemoteAddress).ToString(), mailFromDomain, dkim, spf, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "DMARC report counter for {Domain} not recorded", dmarc.PolicyDomain);
        }

        var auth = new
        {
            spf = spf.AuthResultsValue,
            spfDomain = spf.Domain,
            dkim = dkim.Select(d => new { result = d.AuthResultsValue, domain = d.Domain, selector = d.Selector, reason = d.Reason }),
            dmarc = dmarc.AuthResultsValue,
            dmarcPolicy = dmarc.Disposition.ToString().ToLowerInvariant(),
            fromDomain,
            arc = arc.AuthResultsValue,
            // For the "security" line of the sender details (PROMPT 6.3): whether this hop arrived over TLS.
            tls = session.Tls,
        };
        var msgId = SearchText.Clean(parsed.MessageId);

        // A message without From, or with several, cannot be evaluated by DMARC and is a common spoofing vector.
        if (parsed.SingleFrom is null) // a second From line too: DMARC checks one, a mail program may show the other (BUG-179)
        {
            var bad = new SmtpReply(550, "5.7.1", "Message must have exactly one well-formed From address (RFC 5322 3.6)");
            await LogAllAsync(scope, session, msgId, message.Length, MailLogStatus.Rejected, bad, null, auth, ct);
            return bad;
        }

        // As SenderProof.Result: DMARC passed, or the domain has no DMARC record and SPF or DKIM of exactly that domain did (BUG-748).
        var fromProven = dmarc.Result == DmarcResult.Pass || (dmarc.Result == DmarcResult.None && (dmarc.SpfAligned || dmarc.DkimAligned));

        // Group posting rules let an unauthenticated envelope sender in at RCPT: now only an authenticated identity counts,
        // the From address when it is proven, else nobody. Not allowed then: the members' copies wait for a moderator (BUG-190).
        foreach (var (address, group) in _postingUnverified)
        {
            var who = fromProven ? parsed.SingleFrom.Address : null;
            var again = await scope.ServiceProvider.GetRequiredService<Application.Features.Admin.Directory.GroupPosting>().CheckAsync(group.Tenant, group.Group, who, ct);
            if (again != Application.Features.Admin.Directory.PostingDecision.Allow)
            {
                _moderated.Add(address);
            }
        }

        // DMARC reject policy: refuse in session. A valid ARC chain from a forwarder does not override it here;
        // trusted-forwarder overrides are a tenant setting (Phase 7).
        // Not a report to our own return paths, from the null sender: mail servers seldom sign the bounces they make, so the sender
        // never learned of a refusal by a domain with p=reject (BUG-1025). It counts; its text is not shown (FeedbackProcessor).
        var returned = session.From is { IsNull: true } && session.Recipients.Count > 0
            && session.Recipients.All(rc => _feedback.TryGetValue(rc.Address, out var path) && path is not null);
        if (dmarc.Result == DmarcResult.Fail && dmarc.Disposition == DmarcPolicy.Reject && !returned)
        {
            var reject = new SmtpReply(550, "5.7.1", "Rejected by DMARC policy of " + dmarc.PolicyDomain);
            await LogAllAsync(scope, session, msgId, message.Length, MailLogStatus.Rejected, reject, null, auth, ct);
            return reject;
        }

        // Organisation policies on content (PROMPT 7.4): size, blocked file types, blocked senders in From. They speak for that
        // organisation's recipients only: with people of another one among the recipients the message is taken, and refused for the first alone.
        var refusedByPolicy = new Dictionary<Guid, SmtpReply>();
        {
            var policies = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Policies.PolicyService>();
            var tenants = _recipients.Values.Select(r => r.TenantId).Distinct().ToList();
            var names = parsed.Root.Walk().Where(p => p.FileName is not null).Select(p => p.FileName!).ToList();
            foreach (var t in tenants)
            {
                if (_recipients.Any(r => r.Value.TenantId == t && _maxBytes.GetValueOrDefault(r.Key) is > 0 and var max && message.Length > max))
                {
                    refusedByPolicy[t] = new SmtpReply(552, "5.3.4", "Message too big for this recipient");
                    continue;
                }

                var blocked = await policies.ListAsync(t, null, BlueMail.Application.Features.Admin.Policies.PolicyKeys.BlockedExtensions, ct);
                if (names.Any(n => BlueMail.Application.Features.Admin.Policies.PolicyService.ExtensionBlocked(blocked, n)))
                {
                    refusedByPolicy[t] = new SmtpReply(554, "5.7.1", "Attachment type not accepted by the recipient's organisation");
                }
                else if (BlueMail.Application.Features.Admin.Policies.PolicyService.ListMatches(await policies.ListAsync(t, null, BlueMail.Application.Features.Admin.Policies.PolicyKeys.OrgBlockList, ct), parsed.From[0].Address))
                {
                    refusedByPolicy[t] = new SmtpReply(550, "5.7.1", "Sender blocked by the recipient's organisation");
                }
            }

            if (refusedByPolicy.Count > 0 && refusedByPolicy.Count == tenants.Count)
            {
                var refused = refusedByPolicy[tenants[0]];
                await LogAllAsync(scope, session, msgId, message.Length, MailLogStatus.Rejected, refused, null, auth, ct);
                return refused;
            }
        }

        // Scanner: every leaf part that is a file (attachment, named part, or non-text body).
        var statuses = new Dictionary<string, VirusStatus>(StringComparer.Ordinal);
        var findings = new List<ScanFinding>();
        foreach (var part in parsed.Root.Walk().Where(p => p.IsLeaf && (p.IsAttachment || p.FileName is not null || !p.MediaType.StartsWith("text/", StringComparison.Ordinal))))
        {
            await using var body = part.OpenDecodedBody(message);
            var result = await scanner.ScanAsync(body, part.FileName, ct);
            statuses[part.PartPath] = result.Status switch
            {
                ScanStatus.Malicious => VirusStatus.Infected,
                ScanStatus.Suspicious => VirusStatus.Suspicious,
                _ => VirusStatus.Clean,
            };
            findings.AddRange(result.Findings.Select(x => x with { Path = part.PartPath + "/" + x.Path }));
            if (result.Status == ScanStatus.Malicious)
            {
                var reject = new SmtpReply(554, "5.7.1", "Message contains dangerous content (" + result.Findings.FirstOrDefault()?.Code + ")");
                await LogAllAsync(scope, session, msgId, message.Length, MailLogStatus.Rejected, reject, null, new { auth, findings }, ct);
                return reject;
            }
        }

        if (_feedback.Count > 0)
        {
            // Bounces and complaints about our own outgoing mail (PROMPT 2.4): recorded, not stored as ordinary mail. Only now: a
            // bounce the sender sees in the Inbox is mail from outside, checked (one From, DMARC, policies, scanner) and labelled as
            // such; anyone who got the mail knows its return path (BUG-362).
            message.Position = 0;
            var report = new byte[message.Length];
            await message.ReadExactlyAsync(report, ct);
            // Who sent the report, for the feedback address (BUG-305): the domains it is signed for, and its SPF-checked sender.
            var authenticated = new List<string>();
            if (_feedback.ContainsValue(null))
            {
                message.Position = 0;
                authenticated.AddRange((await new DkimVerifier(new DnsDkimKeyResolver(dns)).VerifyAsync(message, ct))
                    .Where(d => d.Status == DkimStatus.Pass && d.Domain is not null).Select(d => d.Domain!));
                if (spf.Result == SpfResult.Pass && session.From is { IsNull: false } sender)
                {
                    authenticated.Add(sender.Domain);
                }
            }

            var processor = scope.ServiceProvider.GetRequiredService<Application.Features.Sending.FeedbackProcessor>();
            foreach (var queued in _feedback.Values.Distinct())
            {
                await processor.HandleAsync(report, queued, authenticated, ct, JsonSerializer.Serialize(auth), statuses,
                    contentRefused: dmarc.Result == DmarcResult.Fail && dmarc.Disposition != DmarcPolicy.None);
            }
        }

        if (_reports.Count > 0)
        {
            // DMARC and TLS aggregate reports about our domains (PROMPT 7.6): read into admin reports, not stored as mail.
            message.Position = 0;
            var reportBytes = new byte[message.Length];
            await message.ReadExactlyAsync(reportBytes, ct);
            var reportsStored = await scope.ServiceProvider.GetRequiredService<Application.Features.Sending.AggregateReportProcessor>().HandleAsync(reportBytes, ct);
            log.LogInformation("Aggregate report message from {From}: {Stored} report(s) stored", session.From?.Address, reportsStored);
        }

        if (_feedback.Count + _reports.Count > 0 && session.Recipients.All(rc => _feedback.ContainsKey(rc.Address) || _reports.Contains(rc.Address)))
        {
            var reportAccepted = new SmtpReply(250, "2.0.0", "Report received");
            await LogAllAsync(scope, session, null, message.Length, MailLogStatus.Delivered, reportAccepted, null,
                new { feedback = _feedback.Count, reports = _reports.Count }, ct);
            return reportAccepted;
        }

        // Trace headers prepended to the stored copy (RFC 5321 4.4, RFC 8601). Authentication-Results fields that
        // arrive with our authserv-id can only be forged: they are removed (RFC 8601 section 5), so mail programs
        // reading the stored message over IMAP see only ours. Checks above ran on the message as received.
        var arHeader = AuthenticationResults.Build(options.AuthServId, spf, session.From?.Address, dkim, dmarc, arc);
        var received = BuildReceived(session);
        await using var final = new FileStream(Path.Combine(Path.GetTempPath(), "bm-mx-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        // Original-Recipient (RFC 8098 2.3) from the ORCPT parameter: one stored copy serves every recipient of the
        // transaction, so it is written only when there is one; one arriving in the message is never kept.
        var orcpt = session.Recipients.Count == 1 ? session.Recipients[0].OriginalRecipient : null;
        var originalRecipient = orcpt is null ? "" : "Original-Recipient: " + orcpt + "\r\n";
        await final.WriteAsync(Encoding.UTF8.GetBytes(arHeader + received + originalRecipient), ct);
        message.Position = 0;
        await AuthenticationResults.CopyWithoutForgedAsync(message, final, options.AuthServId, ct, ["Original-Recipient"]);
        final.Position = 0;
        var stored = MimeMessage.Parse(final);
        var facts = MessageFacts.Extract(stored, final);
        final.Position = 0;

        var authJson = JsonSerializer.Serialize(auth);
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var filter = scope.ServiceProvider.GetRequiredService<MxSpamFilter>();
        string? html;
        try
        {
            html = parsed.Layout.BodyHtml(message, MessageFacts.MaxBodyTextBytes); // all the reader is shown; the links and images of its beginning (BUG-293)
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or DecoderFallbackException)
        {
            html = null;
        }

        var (links, images) = Application.Features.Antispam.SpamInputs.HtmlFacts(html);
        var spamInput = new SpamInput
        {
            RemoteIp = MxSpamFilter.Normalize(session.RemoteAddress),
            Helo = session.Helo,
            ReverseDns = _ptr,
            Spf = spf.AuthResultsValue,
            Dkim = dkim.Select(d => (d.AuthResultsValue, d.Domain)).ToList(),
            Dmarc = dmarc.AuthResultsValue,
            DmarcPolicy = dmarc.Disposition.ToString().ToLowerInvariant(),
            FromAligned = dmarc.SpfAligned || dmarc.DkimAligned,
            Arc = arc.AuthResultsValue,
            FromAddress = parsed.From[0].Address,
            FromName = parsed.From[0].Name,
            ReplyTo = parsed.ReplyTo.FirstOrDefault()?.Address,
            Subject = parsed.Subject,
            Date = parsed.Date,
            HasMessageId = parsed.MessageId is not null,
            TextBody = facts.BodyText,
            HtmlBody = html,
            Images = images,
            Links = links,
            SuspiciousAttachmentCodes = findings.Where(x => x.Severity == ScanStatus.Suspicious).Select(x => x.Code).ToList(),
            OurHostname = options.Hostname,
        };

        // Recipients that resolve to the same mailbox (alias + primary, group + member) get one copy; each mailbox
        // gets its own verdict (the owner's Bayes model and reputation differ).
        var accepted = session.Recipients.Select(r => _recipients.GetValueOrDefault(r.Address)).Where(r => r is not null).Select(r => r!).ToList();
        var plan = new List<(Guid Tenant, MailboxVerdict Verdict)>();
        foreach (var tenant in accepted.GroupBy(r => r.TenantId))
        {
            var verdicts = await filter.ScoreAsync(tenant.Key, tenant.SelectMany(r => r.MailboxIds).Distinct().ToList(), spamInput, [.. findings.Cast<object>()], ct);
            // Organisation allow list (PROMPT 7.4): authenticated mail from these senders is never spam (suspicious files still count).
            var allow = await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Policies.PolicyService>().ListAsync(tenant.Key, null, BlueMail.Application.Features.Admin.Policies.PolicyKeys.OrgAllowList, ct);
            if (fromProven && BlueMail.Application.Features.Admin.Policies.PolicyService.ListMatches(allow, parsed.From[0].Address))
            {
                verdicts = verdicts.Select(v => v.Final || v.Decision == SpamDecision.Reject ? v : v with { Decision = SpamDecision.Inbox }).ToList();
            }

            plan.AddRange(verdicts.Select(v => (tenant.Key, v)));
        }

        // Moderated groups: the copies for their members wait in quarantine for a moderator (PROMPT 7.3).
        // Not of who is a recipient without that group too: their own copy waits for nobody, as when a colleague sends it.
        var heldMailboxes = accepted.Where(a => _moderated.Contains(a.Address)).SelectMany(a => a.MailboxIds)
            .Except(accepted.Where(a => !_moderated.Contains(a.Address)).SelectMany(a => a.MailboxIds)).ToHashSet();
        plan = plan.Select(p => heldMailboxes.Contains(p.Verdict.MailboxId) && p.Verdict.Decision != SpamDecision.Reject
            ? (p.Tenant, p.Verdict with { Decision = SpamDecision.Quarantine }) : p).ToList();

        // Administrator routing rules (PROMPT 7.4), per tenant: reject, quarantine, redirect, archive copy (BCC).
        var routing = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Policies.RoutingEngine>();
        var routingResolver = scope.ServiceProvider.GetRequiredService<RecipientResolver>();
        var externalBcc = new List<(Guid Tenant, string Address)>();
        var heldByRule = new HashSet<Guid>();
        var relayVerdicts = new Dictionary<Guid, MailboxVerdict>();
        async Task<MailboxVerdict> RelayVerdictAsync(Guid tenant) =>
            relayVerdicts.TryGetValue(tenant, out var known) ? known : relayVerdicts[tenant] = (await filter.ScoreAsync(tenant, [Guid.Empty], spamInput, [.. findings.Cast<object>()], ct))[0];
        var refusedByRule = new HashSet<Guid>();
        var redirected = new HashSet<Guid>();
        var routedOutside = new List<(Guid Tenant, IReadOnlyList<string> Members)>(); // outside members of a group a rule sends to (BUG-741)
        // A group with only outside members has no mailbox here, and the organisation's rules hold for it all the same (BUG-555).
        foreach (var tenant in plan.Select(p => p.Tenant).Concat(accepted.Where(a => a.ExternalMembers is { Count: > 0 }).Select(a => a.TenantId)).Distinct().ToList())
        {
            var routed = new BlueMail.Application.Features.Admin.Policies.RoutedMessage(parsed.From[0].Address, accepted.Where(a => a.TenantId == tenant).Select(a => a.Address).ToList(), parsed.Subject,
                facts.HasAttachments);
            var actions = refusedByPolicy.ContainsKey(tenant) ? [new BlueMail.Application.Features.Admin.Policies.RoutingAction("REJECT")]
                : await routing.EvaluateAsync(tenant, BlueMail.Domain.Tenants.RoutingDirection.Inbound, routed, ct);
            if (actions.FirstOrDefault(a => a.Type == "REJECT") is { } refusal)
            {
                actions = [refusal]; // refused mail is not copied or sent on, whichever rule comes first (as OtherTenantInbound)
            }

            foreach (var action in actions)
            {
                var mine = plan.Where(p => p.Tenant == tenant).ToList();
                switch (action.Type)
                {
                    case "REJECT":
                        heldByRule.Add(tenant);
                        refusedByRule.Add(tenant);
                        plan = plan.Select(p => p.Tenant == tenant ? (p.Tenant, p.Verdict with { Decision = SpamDecision.Reject }) : p).ToList();
                        break;
                    case "QUARANTINE":
                        heldByRule.Add(tenant);
                        plan = plan.Select(p => p.Tenant == tenant && p.Verdict.Decision != SpamDecision.Reject
                            ? (p.Tenant, p.Verdict with { Decision = SpamDecision.Quarantine }) : p).ToList();
                        break;
                    case "REDIRECT" or "BCC" when action.Address is { } target:
                        var r = await routingResolver.ResolveAsync(target, message.Length, ct);
                        if (r.Status == RecipientStatus.Ok && r.TenantId == tenant)
                        {
                            // The best verdict of the organisation's recipients: what every one of them refuses is refused, not copied to an inbox.
                            var template = mine.Select(p => p.Verdict).MinBy(v => v.Decision) ?? await RelayVerdictAsync(tenant);
                            if (action.Type == "REDIRECT")
                            {
                                plan.RemoveAll(p => p.Tenant == tenant);
                                redirected.Add(tenant);
                                routedOutside.RemoveAll(x => x.Tenant == tenant);
                            }

                            plan.AddRange(r.MailboxIds.Where(mb => !plan.Any(p => p.Verdict.MailboxId == mb))
                                .Select(mb => (tenant, template with { MailboxId = mb })));
                            if (r.ExternalMembers is { Count: > 0 } others)
                            {
                                routedOutside.Add((tenant, others));
                            }
                        }
                        else if (action.Type == "BCC" && r.Status == RecipientStatus.NotOurDomain)
                        {
                            externalBcc.Add((tenant, target));
                        }

                        break;
                }
            }
        }

        // External members of groups get the message through the outbound queue, with an SRS return path (PROMPT 7.3).
        // What the organisation refuses they do not get, what it or a moderator holds they get once released, what it redirects goes there only.
        var heldOutside = new Dictionary<Guid, List<string>>();
        var passedOn = accepted.Where(a => a.ExternalMembers is { Count: > 0 } && !redirected.Contains(a.TenantId))
            .Select(a => (Tenant: a.TenantId, Members: a.ExternalMembers!, Moderated: _moderated.Contains(a.Address)))
            .Concat(routedOutside.Select(x => (x.Tenant, x.Members, Moderated: false)));
        foreach (var g in passedOn.Where(g => !refusedByRule.Contains(g.Tenant)).ToList())
        {
            var members = g.Members.Distinct(StringComparer.OrdinalIgnoreCase);
            if (!heldByRule.Contains(g.Tenant) && !g.Moderated)
            {
                externalBcc.AddRange(members.Select(member => (g.Tenant, member)));
            }
            else if ((await RelayVerdictAsync(g.Tenant)).Decision != SpamDecision.Reject)
            {
                var waiting = heldOutside.TryGetValue(g.Tenant, out var list) ? list : heldOutside[g.Tenant] = [];
                waiting.AddRange(members.Where(m => !waiting.Contains(m, StringComparer.OrdinalIgnoreCase)));
            }
        }

        // Copies passed on to outside addresses leave from our addresses: only what the organisation would put in an inbox, as a
        // person's forward never passes on spam (BUG-196). A group with only outside members has no mailbox verdict at all (BUG-216).
        var outside = externalBcc.Count > 0 || accepted.Any(a => a.ExternalMembers is { Count: > 0 } && !redirected.Contains(a.TenantId));
        if (externalBcc.Count > 0)
        {
            var relayable = new HashSet<Guid>();
            foreach (var tenant in externalBcc.Select(x => x.Tenant).Distinct().ToList())
            {
                var relay = await RelayVerdictAsync(tenant);
                var allow = await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Policies.PolicyService>().ListAsync(tenant, null, BlueMail.Application.Features.Admin.Policies.PolicyKeys.OrgAllowList, ct);
                var allowed = !relay.Final && relay.Decision != SpamDecision.Reject && fromProven
                    && BlueMail.Application.Features.Admin.Policies.PolicyService.ListMatches(allow, parsed.From[0].Address);
                if (relay.Decision == SpamDecision.Inbox || allowed)
                {
                    relayable.Add(tenant);
                }
            }

            externalBcc.RemoveAll(x => !relayable.Contains(x.Tenant));
        }

        // Spam above the reject threshold for every recipient is refused in session (PROMPT 2.3): the sender learns
        // it, nothing is stored. With mixed verdicts the message is accepted and the rejecting copies are quarantined.
        // Nothing to deliver here and nothing to pass on (outside-only groups with spam) is refused the same way.
        if (externalBcc.Count == 0 && heldOutside.Count == 0 && plan.All(p => p.Verdict.Decision == SpamDecision.Reject) && (plan.Count > 0 || outside))
        {
            // An administrator's rule says so, not "spam" (BUG-263).
            var reject = (plan.Count > 0 ? plan.All(p => heldByRule.Contains(p.Tenant)) : accepted.All(a => refusedByRule.Contains(a.TenantId)))
                ? new SmtpReply(550, "5.7.1", "Rejected by the recipient's organisation")
                : new SmtpReply(550, "5.7.1", "Message rejected as spam");
            foreach (var r in session.Recipients)
            {
                var tenant = _recipients.GetValueOrDefault(r.Address)?.TenantId ?? Guid.Empty;
                var own = VerdictOf(tenant, plan, relayVerdicts);
                await LogAsync(scope, session, tenant, r.Address, msgId, message.Length, MailLogStatus.Rejected, reject, own?.Score,
                    own is null ? (object)new { auth } : new { auth, report = JsonDocument.Parse(own.ReportJson).RootElement }, ct);
            }

            return reject;
        }

        var rules = scope.ServiceProvider.GetRequiredService<MailboxRules>();
        var receivedAt = DateTimeOffset.UtcNow;
        var raw = new Lazy<byte[]>(() =>
        {
            var pos = final.Position;
            final.Position = 0;
            var buffer = new byte[final.Length];
            final.ReadExactly(buffer);
            final.Position = pos;
            return buffer;
        });
        // Authentication results as an ARC-Authentication-Results value, when we pass the message on.
        var authValue = arHeader[(arHeader.IndexOf(';', StringComparison.Ordinal) + 1)..].Replace("\r\n\t", " ", StringComparison.Ordinal).Trim();
        var delivered = await DeliveredParts.LoadAsync(scope.ServiceProvider.GetService<StackExchange.Redis.IConnectionMultiplexer>(), message,
            session.From?.Address, log, ct);
        var parts = new List<string>();
        var failures = 0;

        // One part that fails (one mailbox, one outside copy) does not keep the others from theirs; the client is told to try again and
        // the next try does only what is missing (BUG-501). After a few the whole system is in trouble: no point in going on.
        async Task Part(string key, Func<Task> deliver)
        {
            parts.Add(key);
            if (delivered.Has(key) || failures >= 3)
            {
                return;
            }

            try
            {
                final.Position = 0;
                await deliver();
                delivered.Add(key);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await delivered.SaveAsync(); // the client hung up while waiting: it sends the message again
                throw;
            }
            catch (Exception ex)
            {
                failures++;
                log.LogError(ex, "Delivery failed for message {MessageId} ({Part})", msgId, key);
                scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().ChangeTracker.Clear(); // or the row that failed fails every later write
            }
        }

        foreach (var group in plan.GroupBy(p => (p.Tenant, Kind: p.Verdict.Decision is SpamDecision.Reject or SpamDecision.Quarantine)))
        {
            if (group.Key.Kind)
            {
                var waiting = group.Select(g => g.Verdict).Where(v => !delivered.Has("mailbox:" + v.MailboxId)).ToList();
                if (waiting.Count > 0)
                {
                    var held = "held:" + string.Join(',', waiting.Select(v => v.MailboxId).Order());
                    var outsideKey = "held-outside:" + group.Key.Tenant;
                    await Part(held, async () =>
                    {
                        var members = delivered.Has(outsideKey) ? [] : heldOutside.GetValueOrDefault(group.Key.Tenant) ?? [];
                        await QuarantineAsync(scope, session, group.Key.Tenant, final, facts, waiting, members, authJson, heldMailboxes, heldByRule.Contains(group.Key.Tenant), ct);
                        delivered.Add(outsideKey);
                        foreach (var v in waiting)
                        {
                            delivered.Add("mailbox:" + v.MailboxId);
                        }
                    });
                }

                parts.AddRange(group.Select(g => "mailbox:" + g.Verdict.MailboxId));
                continue;
            }

            foreach (var v in group.Select(g => g.Verdict))
            {
                await Part("mailbox:" + v.MailboxId, async () =>
                {
                    // Blocked senders, filters, forwarding and vacation of the mailbox (PROMPT 6.8).
                    var incoming = new IncomingMessage(facts, raw.Value, session.From is { IsNull: false } ef ? ef.Address : null, receivedAt,
                        v.Decision == SpamDecision.Spam, v.Final, options.AuthServId, authValue, arc.Status) { StoredAuth = authJson };
                    var rcpts = accepted.Where(a => a.TenantId == group.Key.Tenant && a.MailboxIds.Contains(v.MailboxId)).Select(a => a.Address).ToList();
                    var mailboxPlan = await rules.PlanAsync(group.Key.Tenant, v.MailboxId, rcpts, incoming, ct);
                    var copies = await store.DeliverAsync(new DeliveryRequest(group.Key.Tenant, final, facts, [mailboxPlan.Delivery], receivedAt,
                        authJson, v.Score, v.ReportJson, statuses), ct);
                    await rules.AfterDeliveryAsync(group.Key.Tenant, v.MailboxId, mailboxPlan, incoming, copies[0].ThreadId, copies[0].MessageId);
                });
            }
        }

        foreach (var (tenant, members) in heldOutside)
        {
            // Those with a copy held above are in it already.
            await Part("held-outside:" + tenant, () => scope.ServiceProvider.GetRequiredService<Application.Features.Admin.Directory.GroupPosting>().HoldAsync(tenant, raw.Value,
                session.From?.Address, facts.From?.Address, facts.Subject, [], ct, authJson,
                heldByRule.Contains(tenant) ? Application.Features.Antispam.QuarantineReasons.RoutingRule : Application.Features.Admin.Directory.GroupPosting.ModerationReason, members));
        }

        foreach (var (srsRcpt, (original, srsTenant)) in _srsBounces.Where(b => session.Recipients.Any(r => r.Address.Equals(b.Key, StringComparison.OrdinalIgnoreCase))))
        {
            // The bounce goes back to the original sender, unchanged, from the null sender, a bounded number a day (BUG-364).
            await Part("srs:" + srsRcpt.ToLowerInvariant(),
                () => scope.ServiceProvider.GetRequiredService<Application.Features.Rules.SrsBounces>().RelayAsync(srsTenant, original, raw.Value, msgId, ct));
        }

        foreach (var (bccTenant, bccTarget) in externalBcc.Distinct())
        {
            // Archive copy to an outside address: unchanged message, SRS return path.
            var ourDomain = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Configuration.BmSettings>().MailHostname;
            var srs = scope.ServiceProvider.GetRequiredService<Srs>().Forward(session.From is { IsNull: false } bf ? bf.Address : "", ourDomain[(ourDomain.IndexOf('.') + 1)..]);
            await Part($"copy:{bccTenant}:{bccTarget.ToLowerInvariant()}",
                () => scope.ServiceProvider.GetRequiredService<SystemMail>().SendAsync(bccTenant, null, srs, bccTarget, raw.Value, string.IsNullOrEmpty(srs), null, msgId, ct));
        }

        if (failures > 0)
        {
            // Not acknowledged: the client keeps the message and retries (4xx), so nothing is lost.
            await delivered.SaveAsync();
            var temp = new SmtpReply(451, "4.3.0", "Temporary storage failure, try again later");
            await LogAllAsync(scope, session, msgId, message.Length, MailLogStatus.Deferred, temp, null, auth, ct);
            return temp;
        }

        await delivered.ForgetAsync(parts);

        var ok = new SmtpReply(250, "2.0.0", "Message accepted for delivery");
        foreach (var r in session.Recipients)
        {
            // One log line per recipient with that recipient's outcome.
            var res = _recipients.GetValueOrDefault(r.Address);
            var verdicts = plan.Where(p => res is not null && res.MailboxIds.Contains(p.Verdict.MailboxId)).Select(p => p.Verdict).ToList();
            var waits = verdicts.Any(v => v.Decision is SpamDecision.Reject or SpamDecision.Quarantine)
                        || (verdicts.Count == 0 && res is not null && (heldByRule.Contains(res.TenantId) || _moderated.Contains(r.Address)));
            var status = waits ? MailLogStatus.Quarantined : MailLogStatus.Delivered;
            await LogAsync(scope, session, res?.TenantId ?? Guid.Empty, r.Address, msgId, final.Length, status, ok, verdicts.Count == 0 ? null : verdicts.Max(v => v.Score),
                new { auth, spam = verdicts.Select(v => v.Decision.ToString().ToUpperInvariant()) }, ct);
        }

        // DMARC vouches for the From domain, not for MAIL FROM: only when both are the same domain (BUG-198).
        var envelopeDomain = session.From is { IsNull: false } ed ? ed.Domain.ToLowerInvariant() : null;
        await SuccessDsnAsync(scope, session, spf.Result == SpfResult.Pass || (dmarc.Result == DmarcResult.Pass && envelopeDomain is not null && envelopeDomain == fromDomain),
            parsed.Subject, parsed.MessageId, raw.Value,
            plan, receivedAt, ct);
        return ok;
    }

    /// <summary>
    /// DSN "delivered" (RFC 3461 4.1, RFC 3464) for recipients that asked NOTIFY=SUCCESS and reached a mailbox (spam
    /// folder included; quarantine is not delivery yet). Only for a MAIL FROM that SPF, or DMARC for the same domain, vouched for: a forged sender would
    /// turn the report into backscatter. A failure here is logged; the message is already delivered.
    /// </summary>
    private async Task SuccessDsnAsync(IServiceScope scope, SmtpEnvelope session, bool senderVerified, string? subject, string? messageId, byte[] raw,
        List<(Guid Tenant, MailboxVerdict Verdict)> plan, DateTimeOffset arrival, CancellationToken ct)
    {
        if (session.From is not { IsNull: false } from || !senderVerified)
        {
            return;
        }

        var asked = new List<(Guid Tenant, DsnRecipient Recipient)>();
        foreach (var r in session.Recipients.Where(r => r.NotifySuccess))
        {
            var res = _recipients.GetValueOrDefault(r.Address);
            var verdicts = res is null ? [] : plan.Where(p => res.MailboxIds.Contains(p.Verdict.MailboxId)).Select(p => p.Verdict).ToList();
            if (res is null || verdicts.Count == 0 || verdicts.Any(v => v.Decision is SpamDecision.Reject or SpamDecision.Quarantine))
            {
                continue;
            }

            asked.Add((res.TenantId, new DsnRecipient(r.Address, DsnAction.Delivered, "2.0.0", options.Hostname, "250 2.0.0 delivered to the mailbox",
                DateTimeOffset.UtcNow, r.OriginalRecipient)));
        }

        foreach (var tenant in asked.GroupBy(a => a.Tenant))
        {
            try
            {
                var dsn = DsnBuilder.Build(options.Hostname, from.Address, null, subject ?? "", messageId, DsnBuilder.HeadersOf(raw),
                    tenant.Select(t => t.Recipient).ToList(), arrival, $"dsn-{Guid.NewGuid():N}@{options.Hostname}", DateTimeOffset.UtcNow, from.EnvelopeId);
                await scope.ServiceProvider.GetRequiredService<SystemMail>().SendAsync(tenant.Key, null, "", from.Address, dsn, notification: true, null, null, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Delivery status notification to {Sender} failed", from.Address);
            }
        }
    }

    /// <summary>Held for the tenant's administrators (PROMPT 6.9, 7.6): the content goes to S3, the recipients wait.</summary>
    private static async Task QuarantineAsync(IServiceScope scope, SmtpEnvelope session, Guid tenant, Stream content, MessageFacts facts,
        IReadOnlyList<MailboxVerdict> verdicts, List<string> outside, string authJson, IReadOnlySet<Guid> moderated, bool byRoutingRule, CancellationToken ct)
    {
        var blobs = scope.ServiceProvider.GetRequiredService<BlobStore>();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var sha = await BlobStore.HashAsync(content, ct);
        await BlobRefs.EnsureAsync(db, blobs, tenant, sha, content, ct);

        var top = verdicts.MaxBy(v => v.Score)!;
        db.Quarantine.Add(new QuarantinedMessage
        {
            TenantId = tenant,
            BlobSha256 = sha,
            Size = content.Length,
            EnvelopeFrom = session.From?.Address,
            Recipients = JsonSerializer.Serialize(verdicts.Select(v => v.MailboxId)),
            OutsideRecipients = outside,
            Subject = TextCut.At(facts.Subject, 998),
            FromAddress = facts.From?.Address,
            // A post held only for a group's moderator says so, not "suspicious attachment".
            Reason = BlueMail.Application.Features.Antispam.QuarantineReasons.Of(byRoutingRule, top.Decision == SpamDecision.Reject,
                verdicts.All(v => moderated.Contains(v.MailboxId))),
            AuthResults = authJson,
            SpamScore = top.Score,
            Report = top.ReportJson,
            Status = QuarantineStatus.Held,
        });
        await db.SaveChangesAsync(ct);
    }

    private string BuildReceived(SmtpEnvelope s)
    {
        // "with" values from the IANA registry (RFC 3848, RFC 6531 3.7.3).
        var proto = s.SmtpUtf8 ? (s.Tls ? "UTF8SMTPS" : "UTF8SMTP") : (s.Esmtp ? "ESMTP" : "SMTP") + (s.Tls ? "S" : "");

        var host = _ptr ?? "unknown";
        var date = DateTimeOffset.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture);
        var forClause = s.Recipients.Count == 1 ? "\r\n\tfor <" + s.Recipients[0].Address + ">" : "";
        return $"Received: from {Sanitize(s.Helo)} ({host} [{s.RemoteAddress}])\r\n\tby {options.Hostname} (BlueMail) with {proto}{forClause};\r\n\t{date}\r\n";
    }

    private static string Sanitize(string helo) =>
        new(helo.Where(c => c > 32 && c < 127 && c is not '(' and not ')' and not ';').Take(255).ToArray());

    /// <summary>
    /// The verdict the trace of one organisation shows: its own worst one, never another organisation's, whose rules and score are
    /// not for its administrators (BUG-423). Null when it has none.
    /// </summary>
    public static MailboxVerdict? VerdictOf(Guid tenant, IEnumerable<(Guid Tenant, MailboxVerdict Verdict)> plan, IReadOnlyDictionary<Guid, MailboxVerdict> relayed) =>
        plan.Where(p => p.Tenant == tenant).Select(p => p.Verdict).MaxBy(v => v.Score) ?? relayed.GetValueOrDefault(tenant);

    private async Task LogAllAsync(IServiceScope scope, SmtpEnvelope s, string? msgId, long size, MailLogStatus status, SmtpReply reply, double? spam, object? details,
        CancellationToken ct)
    {
        foreach (var r in s.Recipients)
        {
            var tenant = _recipients.GetValueOrDefault(r.Address)?.TenantId ?? Guid.Empty;
            await LogAsync(scope, s, tenant, r.Address, msgId, size, status, reply, spam, details, ct);
        }
    }

    private async Task LogAsync(IServiceScope scope, SmtpEnvelope s, Guid tenant, string rcpt, string? msgId, long size, MailLogStatus status, SmtpReply reply,
        double? spam, object? details, CancellationToken ct)
    {
        if (tenant == Guid.Empty)
        {
            return; // not ours (relay attempt): logged by the process log, not in a tenant's message trace
        }

        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        db.MailLog.Add(new MailLogEntry
        {
            TenantId = tenant,
            Direction = MailDirection.Inbound,
            RfcMessageId = Trunc(msgId, 998),
            EnvelopeFrom = Trunc(s.From?.Address, 320),
            Rcpt = Trunc(rcpt, 320)!,
            Size = size,
            Status = status,
            RemoteIp = s.RemoteAddress.ToString(),
            RemoteHost = Trunc(_ptr, 255),
            SmtpResponse = Trunc(reply.Code.ToString(CultureInfo.InvariantCulture) + " " + reply.Enhanced + " " + string.Join(' ', reply.Lines), 1000),
            SpamScore = spam,
            Details = details is null ? null : JsonSerializer.Serialize(details),
            OccurredAt = DateTimeOffset.UtcNow,
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // After the delivery an error here would tell the sender to send the message again.
            log.LogWarning(ex, "Could not write mail_log for {Rcpt}", rcpt);
            db.ChangeTracker.Clear();
        }
    }

    private static string? Trunc(string? v, int max) => TextCut.At(v, max);
}
