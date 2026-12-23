using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using BlueMail.Application.Features.Rules;
using BlueMail.Auth;
using BlueMail.Dns;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Outbound;

/// <summary>
/// DMARC aggregate reports to other domains (RFC 7489 7.2, Appendix C): once a day, the previous days' counts the MX
/// kept (mta.dmarc_results) go to the mailto rua of the domain's current _dmarc record as a gzip XML attachment. An
/// address outside the domain's organizational domain must agree first (7.1: "&lt;domain&gt;._report._dmarc.&lt;rua domain&gt;"),
/// so the reports cannot be aimed at a third party. Rows are marked reported either way.
/// </summary>
public sealed class DmarcReportSender(IServiceScopeFactory scopes, DnsClient dns, OutboundOptions options, ILogger<DmarcReportSender> log)
{
    public const int MaxTargets = 5;

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var today = DateOnly.FromDateTime(options.Clock().UtcDateTime);
        // One report (day, domain) in memory at a time: every pending row was read at once (BUG-325).
        var keys = await db.DmarcReportRows.Where(r => r.ReportedAt == null && r.Day < today).Select(r => new { r.Day, r.PolicyDomain }).Distinct()
            .OrderBy(k => k.Day).ThenBy(k => k.PolicyDomain).ToListAsync(ct);
        var sent = 0;
        foreach (var key in keys)
        {
            var rows = await db.DmarcReportRows.AsNoTracking().Where(r => r.ReportedAt == null && r.Day == key.Day && r.PolicyDomain == key.PolicyDomain)
                .OrderBy(r => r.Id).Take(Application.Features.Sending.DmarcTally.MaxRowsPerDomainDay).ToListAsync(ct);
            if (rows.Count == 0)
            {
                continue;
            }

            try
            {
                var targets = new List<string>();
                foreach (var to in await RuaAsync(key.PolicyDomain, ct))
                {
                    bool accepts;
                    try
                    {
                        accepts = await AcceptsAsync(key.PolicyDomain, to, Txt, ct);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        // The address is the domain owner's text: a lookup it breaks skips that address, never the run (BUG-154).
                        log.LogWarning(e, "DMARC report for {Domain}: could not check {Target}", key.PolicyDomain, to);
                        continue;
                    }

                    if (accepts)
                    {
                        targets.Add(to);
                    }
                    else
                    {
                        log.LogInformation("DMARC report for {Domain} not sent to {Target}: that domain has not agreed (RFC 7489 7.1)", key.PolicyDomain, to);
                    }
                }

                if (targets.Count > 0)
                {
                    var (xml, reportId) = Build(scope.ServiceProvider.GetRequiredService<BmSettings>(), key.Day, key.PolicyDomain, rows);
                    foreach (var to in targets)
                    {
                        try
                        {
                            await using var own = scopes.CreateAsyncScope(); // what a failed delivery leaves in its context fails no other (BUG-526)
                            await DeliverAsync(own.ServiceProvider, own.ServiceProvider.GetRequiredService<BlueMailDbContext>(), to, key.PolicyDomain, key.Day, reportId, xml, ct);
                            sent++;
                        }
                        // One target's failure never holds back the others (BUG-154).
                        catch (Exception e) when (!ct.IsCancellationRequested)
                        {
                            log.LogWarning(e, "DMARC report for {Domain} to {Target} failed", key.PolicyDomain, to);
                        }
                    }
                }
            }
            // One domain's report never holds back the others: this one stayed first in line for ever (BUG-498).
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogError(e, "DMARC report for {Domain} was not made", key.PolicyDomain);
            }

            var at = options.Clock();
            await db.DmarcReportRows.Where(r => r.ReportedAt == null && r.Day == key.Day && r.PolicyDomain == key.PolicyDomain)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ReportedAt, at), ct);
        }

        var keepFrom = today.AddDays(-TlsReportSender.RetentionDays); // reported counters: a month, as for TLS reports
        await db.DmarcReportRows.Where(r => r.ReportedAt != null && r.Day < keepFrom).ExecuteDeleteAsync(ct);
        return sent;
    }

    private async Task<IReadOnlyList<string>> Txt(string name, CancellationToken ct) =>
        (await dns.ResolveAsync(name, DnsType.TXT, ct)).Data<TxtData>().Select(t => t.Text).ToList();

    /// <summary>The mailto addresses of the domain's DMARC record now; a size limit suffix ("!10m", RFC 7489 6.2) is dropped.</summary>
    private async Task<List<string>> RuaAsync(string domain, CancellationToken ct)
    {
        var record = (await Txt("_dmarc." + domain, ct)).Select(DmarcRecord.Parse).FirstOrDefault(r => r is not null);
        return record is null ? [] : Targets(record.Rua);
    }

    public static List<string> Targets(IEnumerable<string> rua) =>
        rua.Where(u => u.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            .Select(u => Uri.UnescapeDataString(u[7..].Split('!')[0]).Trim())
            .Where(a => a.LastIndexOf('@') is var at && at > 0 && at < a.Length - 1
                        && !a.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) && !a.Contains(',', StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTargets).ToList();

    /// <summary>
    /// RFC 7489 7.1: a report address in another organizational domain needs a "v=DMARC1" TXT at
    /// "&lt;policy domain&gt;._report._dmarc.&lt;address domain&gt;".
    /// </summary>
    public static async Task<bool> AcceptsAsync(string policyDomain, string address, Func<string, CancellationToken, Task<IReadOnlyList<string>>> txt,
        CancellationToken ct, PublicSuffixList? psl = null)
    {
        psl ??= PublicSuffixList.Default;
        var target = address[(address.LastIndexOf('@') + 1)..].ToLowerInvariant();
        var domain = policyDomain.ToLowerInvariant();
        if (string.Equals(psl.OrganizationalDomain(target) ?? target, psl.OrganizationalDomain(domain) ?? domain, StringComparison.Ordinal))
        {
            return true;
        }

        return (await txt($"{domain}._report._dmarc.{target}", ct)).Any(t => t.TrimStart().StartsWith("v=DMARC1", StringComparison.Ordinal));
    }

    /// <summary>The aggregate report (RFC 7489 Appendix C) of one day for one policy domain, and its report id.</summary>
    public static (string Xml, string ReportId) Build(BmSettings settings, DateOnly day, string domain, IReadOnlyList<DmarcReportRow> rows)
    {
        // The names are strangers' text, and XML has no way to write most control characters: the writer throws (BUG-498).
        static string X(string v) => v.All(System.Xml.XmlConvert.IsXmlChar) ? v : string.Concat(v.Where(System.Xml.XmlConvert.IsXmlChar));
        var org = settings.MailHostname[(settings.MailHostname.IndexOf('.') + 1)..];
        var reportId = $"{day:yyyyMMdd}-{domain}@{org}";
        var begin = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
        var policy = rows.OrderByDescending(r => r.Id).First().Policy.Split(';');
        string P(int i) => i < policy.Length ? policy[i] : "";

        var published = new XElement("policy_published", new XElement("domain", domain), new XElement("adkim", P(2)), new XElement("aspf", P(3)),
            new XElement("p", P(0)));
        if (P(1).Length > 0)
        {
            published.Add(new XElement("sp", P(1)));
        }

        published.Add(new XElement("pct", P(4)));
        var feedback = new XElement("feedback",
            new XElement("report_metadata",
                new XElement("org_name", org),
                new XElement("email", "postmaster@" + org),
                new XElement("report_id", reportId),
                new XElement("date_range", new XElement("begin", begin), new XElement("end", begin + 86399))),
            published);

        // One record per visible combination; rows that differ only in what the report does not show are added up.
        foreach (var g in rows.GroupBy(r => (r.SourceIp, r.HeaderFrom, r.Disposition, r.DkimAligned, r.SpfAligned, r.DkimResults, r.SpfDomain, r.SpfResult))
                     .OrderByDescending(g => g.Sum(r => r.Count)))
        {
            var auth = new XElement("auth_results");
            foreach (var line in g.Key.DkimResults.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split(' ');
                var dkim = new XElement("dkim", new XElement("domain", X(parts[0])));
                if (parts.Length > 2 && parts[1].Length > 0)
                {
                    dkim.Add(new XElement("selector", X(parts[1])));
                }

                dkim.Add(new XElement("result", parts[^1]));
                auth.Add(dkim);
            }

            auth.Add(new XElement("spf", new XElement("domain", X(g.Key.SpfDomain)), new XElement("scope", "mfrom"), new XElement("result", g.Key.SpfResult)));
            feedback.Add(new XElement("record",
                new XElement("row",
                    new XElement("source_ip", g.Key.SourceIp),
                    new XElement("count", g.Sum(r => r.Count)),
                    new XElement("policy_evaluated",
                        new XElement("disposition", g.Key.Disposition),
                        new XElement("dkim", g.Key.DkimAligned ? "pass" : "fail"),
                        new XElement("spf", g.Key.SpfAligned ? "pass" : "fail"))),
                new XElement("identifiers", new XElement("header_from", X(g.Key.HeaderFrom))),
                auth));
        }

        var xml = new XDocument(new XDeclaration("1.0", "UTF-8", null), feedback);
        return (xml.Declaration + "\n" + xml.Root!.ToString(SaveOptions.DisableFormatting), reportId);
    }

    private static byte[] Gzip(string xml)
    {
        var buffer = new MemoryStream();
        using (var gz = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(Encoding.UTF8.GetBytes(xml));
        }

        return buffer.ToArray();
    }

    private async Task DeliverAsync(IServiceProvider sp, BlueMailDbContext db, string to, string domain, DateOnly day, string reportId, string xml, CancellationToken ct)
    {
        var settings = sp.GetRequiredService<BmSettings>();
        var org = settings.MailHostname[(settings.MailHostname.IndexOf('.') + 1)..];
        var gz = Gzip(xml);
        var begin = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
        var fileName = $"{org}!{domain}!{begin}!{begin + 86399}.xml.gz"; // RFC 7489 7.2.1.1
        var tenant = await db.Domains.IgnoreQueryFilters().Where(d => d.Domain == org && d.DeletedAt == null).Select(d => (Guid?)d.TenantId).FirstOrDefaultAsync(ct)
                     ?? await db.Tenants.IgnoreQueryFilters().Where(t => t.Kind == TenantKind.Platform && t.DeletedAt == null).Select(t => t.Id).FirstAsync(ct);
        var message = new MessageBuilder
        {
            From = new MailboxAddress(null, "dmarc-noreply@" + org),
            To = [new MailboxAddress(null, to)],
            Subject = $"Report Domain: {domain} Submitter: {org} Report-ID: <{reportId}>", // RFC 7489 7.2.1.1
            Date = options.Clock(),
            MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
            TextBody = $"This is an aggregate DMARC report from {org} for {domain} (RFC 7489).",
            Attachments = [new BuilderAttachment { FileName = fileName, ContentType = "application/gzip", Open = () => new MemoryStream(gz, writable: false) }],
        }.ToBytes();
        var mail = sp.GetRequiredService<SystemMail>();
        var signed = await mail.SignAsync(tenant, org, message, ct);
        await mail.SendAsync(tenant, null, "", to, signed, notification: true, null, null, ct);
    }
}
