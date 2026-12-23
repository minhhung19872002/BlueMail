using System.Globalization;
using BlueMail.Auth;
using BlueMail.Dkim;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Sending;

/// <summary>
/// What the MX counts for DMARC aggregate reports to other domains (RFC 7489 7.2): one row per day and outcome, only
/// for messages whose applied DMARC record asks for reports (rua). The Outbound process sends them (DmarcReportSender).
/// </summary>
public static class DmarcTally
{
    /// <summary>
    /// Rows one policy domain gets a day, and all domains together. Every outcome a sender varies (its address, the connecting IP)
    /// was a new row, so one sender with a reporting domain wrote as many rows as messages, and the report sender read them all
    /// at once (BUG-325). Past a bound existing rows still count; new outcomes are left out of that day's report.
    /// </summary>
    public const int MaxRowsPerDomainDay = 500;

    public const int MaxRowsPerDay = 50_000;

    /// <summary>policy_published as stored: "p;sp;adkim;aspf;pct" (sp empty when the record has none).</summary>
    public static string Policy(DmarcRecord r) => string.Join(';', Name(r.Policy), r.SubdomainPolicy is { } sp ? Name(sp) : "", r.StrictDkim ? "s" : "r",
        r.StrictSpf ? "s" : "r", r.Percent.ToString(CultureInfo.InvariantCulture));

    public static string Name(DmarcPolicy p) => p.ToString().ToLowerInvariant();

    /// <summary>
    /// "domain selector result" per signature, at most four (the report's auth_results/dkim). Both names are the sender's text, unchecked
    /// in a damaged signature: only signatures whose names could be DNS names are reported (BUG-498).
    /// </summary>
    public static string DkimLines(IReadOnlyList<DkimResult> dkim) =>
        string.Join('\n', dkim.Where(d => IsName(d.Domain) && (string.IsNullOrEmpty(d.Selector) || IsName(d.Selector))).Take(4).Select(d => $"{d.Domain!.ToLowerInvariant()} {d.Selector ?? ""} {d.AuthResultsValue}"));

    private static bool IsName(string? s) => s is { Length: > 0 and <= 253 } && !s.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || char.IsSurrogate(c));

    public static async Task RecordAsync(BlueMailDbContext db, DateOnly day, DmarcOutcome dmarc, string sourceIp, string envelopeFrom,
        IReadOnlyList<DkimResult> dkim, SpfOutcome spf, CancellationToken ct)
    {
        if (dmarc.Record is not { Rua.Count: > 0 } record || dmarc.PolicyDomain is null || dmarc.Result is not (DmarcResult.Pass or DmarcResult.Fail))
        {
            return;
        }

        var disposition = dmarc.Result == DmarcResult.Fail ? Name(dmarc.Disposition) : "none";
        var policyDomain = dmarc.PolicyDomain.ToLowerInvariant();
        var headerFrom = dmarc.FromDomain.ToLowerInvariant();
        var envelope = envelopeFrom.ToLowerInvariant();
        var dkimLines = DkimLines(dkim);
        var spfDomain = spf.Domain.ToLowerInvariant();
        var spfResult = spf.AuthResultsValue;
        var policy = Policy(record);
        var counted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE mta.dmarc_results SET count = count + 1, policy = {policy}
            WHERE day = {day} AND policy_domain = {policyDomain} AND header_from = {headerFrom} AND source_ip = {sourceIp}
              AND envelope_from = {envelope} AND disposition = {disposition} AND dkim_aligned = {dmarc.DkimAligned} AND spf_aligned = {dmarc.SpfAligned}
              AND dkim_results = {dkimLines} AND spf_domain = {spfDomain} AND spf_result = {spfResult}
            """, ct);
        if (counted > 0)
        {
            return;
        }

        var full = (await db.Database.SqlQuery<bool>($"""
            SELECT (SELECT count(*) FROM (SELECT 1 FROM mta.dmarc_results WHERE day = {day} AND policy_domain = {policyDomain} LIMIT {MaxRowsPerDomainDay}) d) >= {MaxRowsPerDomainDay}
                OR (SELECT count(*) FROM (SELECT 1 FROM mta.dmarc_results WHERE day = {day} LIMIT {MaxRowsPerDay}) a) >= {MaxRowsPerDay} AS value
            """).ToListAsync(ct))[0];
        if (full)
        {
            return;
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mta.dmarc_results (day, policy_domain, policy, header_from, source_ip, envelope_from, disposition, dkim_aligned, spf_aligned,
                                           dkim_results, spf_domain, spf_result, count)
            VALUES ({day}, {policyDomain}, {policy}, {headerFrom}, {sourceIp}, {envelope}, {disposition}, {dmarc.DkimAligned}, {dmarc.SpfAligned},
                    {dkimLines}, {spfDomain}, {spfResult}, 1)
            ON CONFLICT (day, policy_domain, header_from, source_ip, envelope_from, disposition, dkim_aligned, spf_aligned, dkim_results, spf_domain, spf_result)
            DO UPDATE SET count = mta.dmarc_results.count + 1, policy = EXCLUDED.policy
            """, ct);
    }
}
