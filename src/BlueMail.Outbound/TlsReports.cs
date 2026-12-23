using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueMail.Application.Features.Rules;
using BlueMail.Dns;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Outbound;

/// <summary>
/// SMTP TLS reporting (RFC 8460): once a day, for every recipient domain that publishes <c>_smtp._tls</c> with a rua,
/// the previous days' outcomes counted by the delivery worker are sent as a gzip JSON report - by mail (DKIM-signed,
/// RFC 8460 5.3) or HTTPS POST. Rows are marked reported either way, so a domain without rua is not looked up again.
/// </summary>
public sealed class TlsReportSender(IServiceScopeFactory scopes, DnsClient dns, IHttpClientFactory http, OutboundOptions options, ILogger<TlsReportSender> log)
{
    public const int RetentionDays = 30;

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var today = DateOnly.FromDateTime(options.Clock().UtcDateTime);
        var pending = await db.TlsResults.AsNoTracking().Where(r => r.ReportedAt == null && r.Day < today).ToListAsync(ct);
        var sent = 0;
        foreach (var batch in pending.GroupBy(r => (r.Day, r.PolicyDomain)))
        {
            try
            {
                var rua = await RuaAsync(batch.Key.PolicyDomain, ct);
                if (rua.Count > 0)
                {
                    var (json, reportId) = Build(scope.ServiceProvider.GetRequiredService<BmSettings>(), batch.Key.Day, batch.Key.PolicyDomain, batch.ToList());
                    foreach (var target in rua)
                    {
                        try
                        {
                            await using var own = scopes.CreateAsyncScope(); // what a failed delivery leaves in its context fails no other
                            await DeliverAsync(own.ServiceProvider, own.ServiceProvider.GetRequiredService<BlueMailDbContext>(), target, batch.Key.PolicyDomain, batch.Key.Day,
                                reportId, json, ct);
                            sent++;
                        }
                        // One target's failure (unreachable, refused, a mailto: address that does not parse…) never holds back the others.
                        catch (Exception e) when (!ct.IsCancellationRequested)
                        {
                            log.LogWarning(e, "TLS report for {Domain} to {Target} failed", batch.Key.PolicyDomain, target);
                        }
                    }
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogError(e, "TLS report for {Domain} was not made", batch.Key.PolicyDomain);
            }

            // Settled one by one: marked together at the end, a run that was cut off sent every report again, each hour (BUG-526).
            var at = options.Clock();
            var ids = batch.Select(r => r.Id).ToList();
            await db.TlsResults.Where(r => ids.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.ReportedAt, at), ct);
        }

        // Reported counters are kept a month for questions about a report, then go (the table would only grow).
        var keepFrom = today.AddDays(-RetentionDays);
        await db.TlsResults.Where(r => r.ReportedAt != null && r.Day < keepFrom).ExecuteDeleteAsync(ct);
        return sent;
    }

    /// <summary>rua targets from "v=TLSRPTv1; rua=mailto:a@b,https://..." (RFC 8460 3).</summary>
    private async Task<List<string>> RuaAsync(string domain, CancellationToken ct)
    {
        var txt = await dns.ResolveAsync("_smtp._tls." + domain, DnsType.TXT, ct);
        var record = txt.Data<TxtData>().Select(t => t.Text).FirstOrDefault(t => t.StartsWith("v=TLSRPTv1", StringComparison.OrdinalIgnoreCase));
        return record is null ? [] : ParseRua(record);
    }

    /// <summary>The usable rua targets of a TLSRPT record: mailto: and https:// URLs that parse (the record is the recipient
    /// domain owner's text; one unparsable URL used to throw out of the run and hold every domain's reports back).</summary>
    public static List<string> ParseRua(string record)
    {
        var rua = record.Split(';').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("rua=", StringComparison.OrdinalIgnoreCase));
        return rua is null
            ? []
            : rua[4..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(u => u.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                            || (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(u, UriKind.Absolute, out var https)
                                && BlueMail.Infrastructure.Net.SafeHttpFetcher.HasIdnHost(https)))
                .Take(5).ToList();
    }

    public static (string Json, string ReportId) Build(BmSettings settings, DateOnly day, string domain, List<Domain.Mail.TlsResult> rows)
    {
        var org = PlatformDomain(settings);
        var reportId = $"{day:yyyyMMdd}-{domain}@{org}";
        var start = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var policies = new JsonArray();
        // One entry per applied policy (RFC 8460 4.4): a TLSA policy is per MX host, so two hosts with other records are two entries.
        foreach (var p in rows.GroupBy(r => (r.PolicyType, r.PolicyString)).Select(g => (Key: g.Key.PolicyType, Text: g.Key.PolicyString, Rows: g)))
        {
            var failures = new JsonArray();
            foreach (var f in p.Rows.Where(r => r.FailureType is not null).GroupBy(r => (r.FailureType, r.SendingIp, r.MxHost, r.ReceivingIp)))
            {
                var d = new JsonObject { ["result-type"] = f.Key.FailureType, ["failed-session-count"] = f.Sum(r => r.Count) };
                if (f.Key.SendingIp.Length > 0)
                {
                    d["sending-mta-ip"] = f.Key.SendingIp;
                }

                if (f.Key.MxHost.Length > 0)
                {
                    d["receiving-mx-hostname"] = f.Key.MxHost;
                }

                if (f.Key.ReceivingIp.Length > 0)
                {
                    d["receiving-ip"] = f.Key.ReceivingIp;
                }

                failures.Add(d);
            }

            var policy = new JsonObject { ["policy-type"] = p.Key };
            if (p.Text is { Length: > 0 })
            {
                policy["policy-string"] = new JsonArray(p.Text.Split('\n').Select(l => (JsonNode)l!).ToArray());
            }

            policy["policy-domain"] = domain;
            policy["mx-host"] = new JsonArray(p.Rows.Select(r => r.MxHost).Where(m => m.Length > 0).Distinct().Select(m => (JsonNode)m!).ToArray());
            policies.Add(new JsonObject
            {
                ["policy"] = policy,
                ["summary"] = new JsonObject
                {
                    ["total-successful-session-count"] = p.Rows.Where(r => r.FailureType is null).Sum(r => r.Count),
                    ["total-failure-session-count"] = p.Rows.Where(r => r.FailureType is not null).Sum(r => r.Count),
                },
                ["failure-details"] = failures,
            });
        }

        var report = new JsonObject
        {
            ["organization-name"] = org,
            ["date-range"] = new JsonObject
            {
                ["start-datetime"] = start.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["end-datetime"] = start.AddDays(1).AddSeconds(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            },
            ["contact-info"] = "postmaster@" + org,
            ["report-id"] = reportId,
            ["policies"] = policies,
        };
        return (report.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), reportId);
    }

    private static string PlatformDomain(BmSettings s) => s.MailHostname[(s.MailHostname.IndexOf('.') + 1)..];

    private static byte[] Gzip(string json)
    {
        var buffer = new MemoryStream();
        using (var gz = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(System.Text.Encoding.UTF8.GetBytes(json));
        }

        return buffer.ToArray();
    }

    private async Task DeliverAsync(IServiceProvider sp, BlueMailDbContext db, string target, string domain, DateOnly day, string reportId, string json, CancellationToken ct)
    {
        var settings = sp.GetRequiredService<BmSettings>();
        var org = PlatformDomain(settings);
        var gz = Gzip(json);
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
        var fileName = $"{org}!{domain}!{start}!{start + 86399}!{Guid.NewGuid():N}.json.gz"; // RFC 8460 5.3
        if (target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            using var client = http.CreateClient("tlsrpt");
            using var content = new ByteArrayContent(gz);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/tlsrpt+gzip");
            // Only the status is read: PostAsync read the whole answer of the domain's server into memory (up to 2 GB, BUG-302).
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(target)) { Content = content };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            return;
        }

        var to = Uri.UnescapeDataString(target[7..]);
        var tenant = await db.Domains.IgnoreQueryFilters().Where(d => d.Domain == org && d.DeletedAt == null).Select(d => (Guid?)d.TenantId).FirstOrDefaultAsync(ct)
                     ?? await db.Tenants.IgnoreQueryFilters().Where(t => t.Kind == TenantKind.Platform && t.DeletedAt == null).Select(t => t.Id).FirstAsync(ct);
        var from = "tlsrpt@" + org;
        var message = new MessageBuilder
        {
            From = new MailboxAddress(null, from),
            To = [new MailboxAddress(null, to)],
            Subject = $"Report Domain: {domain} Submitter: {org} Report-ID: <{reportId}>",
            Date = options.Clock(),
            MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
            TextBody = $"This is an aggregate TLS report from {org} (RFC 8460).",
            Attachments = [new BuilderAttachment { FileName = fileName, ContentType = "application/tlsrpt+gzip", Open = () => new MemoryStream(gz, writable: false) }],
            ExtraHeaders = [("TLS-Report-Domain", domain), ("TLS-Report-Submitter", org)],
        }.ToBytes();
        var mail = sp.GetRequiredService<SystemMail>();
        var signed = await mail.SignAsync(tenant, org, message, ct);
        await mail.SendAsync(tenant, null, "", to, signed, notification: true, null, null, ct);
    }
}
