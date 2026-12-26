using System.Globalization;
using System.Text;
using BlueMail.Dkim;
using BlueMail.Dns;

namespace BlueMail.Auth;

public enum DmarcPolicy { None, Quarantine, Reject }

public enum DmarcResult { None, Pass, Fail, TempError, PermError }

public sealed record DmarcRecord(DmarcPolicy Policy, DmarcPolicy? SubdomainPolicy, int Percent, bool StrictDkim, bool StrictSpf,
    IReadOnlyList<string> Rua, IReadOnlyList<string> Ruf)
{
    /// <summary>Parses a "v=DMARC1; p=...; ..." record (RFC 7489 6.3). Null when it is not a valid DMARC record.</summary>
    public static DmarcRecord? Parse(string txt)
    {
        // Unlike in a DKIM key, a mistake after the version is passed over (6.3): "v=DMARC1; p=reject; pct" still says reject.
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in txt.Split(';'))
        {
            var pair = part.Split('=', 2, StringSplitOptions.TrimEntries);
            if (tags.Count == 0 && pair is not ["v", "DMARC1"])
            {
                return null; // the version comes first
            }

            if (pair is [{ Length: > 0 } name, var value])
            {
                tags.TryAdd(name, value);
            }
        }

        static DmarcPolicy? Policy(string? s) => s?.ToLowerInvariant() switch
        {
            "none" => DmarcPolicy.None,
            "quarantine" => DmarcPolicy.Quarantine,
            "reject" => DmarcPolicy.Reject,
            _ => null,
        };

        var rua = Uris(tags.GetValueOrDefault("rua"));
        var p = Policy(tags.GetValueOrDefault("p"));
        if (p is null)
        {
            // 6.6.3: a record with an invalid or missing p= but a valid rua is treated as p=none.
            if (rua.Count == 0)
            {
                return null;
            }

            p = DmarcPolicy.None;
        }

        var pct = tags.TryGetValue("pct", out var pctText) && int.TryParse(pctText, NumberStyles.None, CultureInfo.InvariantCulture, out var pv) ? Math.Clamp(pv, 0, 100) : 100;
        return new DmarcRecord(p.Value, Policy(tags.GetValueOrDefault("sp")), pct,
            string.Equals(tags.GetValueOrDefault("adkim"), "s", StringComparison.OrdinalIgnoreCase),
            string.Equals(tags.GetValueOrDefault("aspf"), "s", StringComparison.OrdinalIgnoreCase),
            rua, Uris(tags.GetValueOrDefault("ruf")));
    }

    private static List<string> Uris(string? v) =>
        string.IsNullOrWhiteSpace(v) ? [] : v.Split(',').Select(u => u.Trim()).Where(u => u.Length > 0).ToList();
}

public sealed record DmarcOutcome(DmarcResult Result, string FromDomain, DmarcPolicy Disposition, DmarcRecord? Record, string? PolicyDomain,
    bool SpfAligned, bool DkimAligned, string Reason)
{
    public string AuthResultsValue => Result.ToString().ToLowerInvariant();
}

/// <summary>
/// DMARC evaluation (RFC 7489): policy discovery at the From domain then its organizational domain (Public Suffix
/// List), identifier alignment (relaxed = same organizational domain, strict = equal), pct sampling, sp= for
/// subdomains. The SMTP layer decides what to do with <see cref="DmarcOutcome.Disposition"/>.
/// </summary>
public sealed class DmarcEvaluator(DnsClient dns, PublicSuffixList? psl = null)
{
    private readonly PublicSuffixList _psl = psl ?? PublicSuffixList.Default;

    public Func<int> Sampler { get; init; } = () => Random.Shared.Next(100);

    public async Task<DmarcOutcome> EvaluateAsync(string? fromDomain, SpfOutcome spf, string? mailFromDomain, IReadOnlyList<DkimResult> dkim, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(fromDomain))
        {
            return new DmarcOutcome(DmarcResult.PermError, "", DmarcPolicy.None, null, null, false, false, "no single From domain");
        }

        // Looked up and compared in its ASCII form: "côngty.vn" went to DNS as "c?ngty.vn", so no policy ever held (BUG-379).
        if (AsciiName(fromDomain) is not { } from)
        {
            return new DmarcOutcome(DmarcResult.PermError, fromDomain, DmarcPolicy.None, null, null, false, false, "From domain is not a valid name");
        }

        var org = _psl.OrganizationalDomain(from) ?? from;
        var (lookup, record, policyDomain) = await DiscoverAsync(from, org, ct);
        if (lookup == DnsStatus.TempFail)
        {
            return new DmarcOutcome(DmarcResult.TempError, from, DmarcPolicy.None, null, null, false, false, "policy lookup failed");
        }

        if (record is null)
        {
            // Without a policy the result is "none", but what SPF and DKIM prove of the From domain itself is still worth knowing (BUG-743).
            return new DmarcOutcome(DmarcResult.None, from, DmarcPolicy.None, null, null, SpfAligned(true), DkimAligned(true), "no policy");
        }

        var spfAligned = SpfAligned(record.StrictSpf);
        var dkimAligned = DkimAligned(record.StrictDkim);
        if (spfAligned || dkimAligned)
        {
            return new DmarcOutcome(DmarcResult.Pass, from, DmarcPolicy.None, record, policyDomain, spfAligned, dkimAligned, "aligned");
        }

        // Subdomain policy applies when the policy came from the organizational domain for a different From domain.
        var policy = policyDomain != from && record.SubdomainPolicy is { } sp ? sp : record.Policy;
        if (record.Percent < 100 && Sampler() >= record.Percent)
        {
            policy = policy switch { DmarcPolicy.Reject => DmarcPolicy.Quarantine, DmarcPolicy.Quarantine => DmarcPolicy.None, _ => policy }; // 6.6.4
        }

        return new DmarcOutcome(DmarcResult.Fail, from, policy, record, policyDomain, false, false, "not aligned");

        bool SpfAligned(bool strict) => spf.Result == SpfResult.Pass && mailFromDomain is not null && Aligned(mailFromDomain, from, strict);
        bool DkimAligned(bool strict) => dkim.Any(d => d.Status == DkimStatus.Pass && d.Domain is not null && Aligned(d.Domain, from, strict));
    }

    private static readonly System.Globalization.IdnMapping Idn = new();

    /// <summary>
    /// The domain in lower-case A-labels (xn--) without a final dot, or null when it is no name DNS and mail take. "_" and a hyphen at an
    /// edge are no host name, but mail is sent from such subdomains, so they are names here
    /// and belong to the policy of the domain above them.
    /// </summary>
    public static string? AsciiName(string domain)
    {
        try
        {
            var name = domain.Trim().TrimEnd('.');
            name = (Ascii.IsValid(name) ? name : Idn.GetAscii(name.Normalize(NormalizationForm.FormC))).ToLowerInvariant();
            return name.Length <= 253 && name.Split('.').All(l => l.Length is > 0 and <= 63 && l.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ? name : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private bool Aligned(string identifier, string from, bool strict)
    {
        if (AsciiName(identifier) is not { } id)
        {
            return false;
        }

        if (strict)
        {
            return id == from;
        }

        return string.Equals(_psl.OrganizationalDomain(id) ?? id, _psl.OrganizationalDomain(from) ?? from, StringComparison.Ordinal);
    }

    private async Task<(DnsStatus Status, DmarcRecord? Record, string? Domain)> DiscoverAsync(string from, string org, CancellationToken ct)
    {
        foreach (var domain in from == org ? new[] { from } : [from, org])
        {
            var (status, texts) = await dns.LookupTxtAsync("_dmarc." + domain, ct);
            if (status == DnsStatus.TempFail)
            {
                return (status, null, null);
            }

            var records = texts.Select(DmarcRecord.Parse).Where(r => r is not null).ToList();
            if (records.Count == 1)
            {
                return (DnsStatus.Ok, records[0], domain);
            }

            // Several valid records: as if none (6.6.3), keep looking at the organizational domain.
        }

        return (DnsStatus.NoData, null, null);
    }
}

/// <summary>Builds the Authentication-Results header (RFC 8601) added by BlueMail.Mx.</summary>
public static class AuthenticationResults
{
    public static string Build(string authServId, SpfOutcome spf, string? mailFrom, IReadOnlyList<DkimResult> dkim, DmarcOutcome dmarc, ArcResult arc)
    {
        var sb = new StringBuilder("Authentication-Results: ").Append(authServId);
        sb.Append(";\r\n\tspf=").Append(spf.AuthResultsValue).Append(" smtp.mailfrom=").Append(Value(string.IsNullOrEmpty(mailFrom) ? spf.Domain : mailFrom));
        if (dkim.Count == 0)
        {
            sb.Append(";\r\n\tdkim=none");
        }

        foreach (var d in dkim)
        {
            sb.Append(";\r\n\tdkim=").Append(d.AuthResultsValue);
            if (d.Status != DkimStatus.Pass)
            {
                sb.Append(" (").Append(Comment(d.Reason)).Append(')');
            }

            if (d.Domain is not null)
            {
                sb.Append(" header.d=").Append(Value(d.Domain));
            }

            if (d.Selector is not null)
            {
                sb.Append(" header.s=").Append(Value(d.Selector));
            }
        }

        sb.Append(";\r\n\tdmarc=").Append(dmarc.AuthResultsValue);
        if (dmarc.Record is { } r)
        {
            sb.Append(" (p=").Append(r.Policy.ToString().ToLowerInvariant()).Append(" dis=").Append(dmarc.Disposition.ToString().ToLowerInvariant()).Append(')');
        }

        if (dmarc.FromDomain.Length > 0)
        {
            sb.Append(" header.from=").Append(Value(dmarc.FromDomain));
        }

        sb.Append(";\r\n\tarc=").Append(arc.AuthResultsValue);
        return sb.Append("\r\n").ToString();
    }

    // Tags of a stranger's signature end up in this header: a lone CR or another control character must not (BUG-451).
    private static string Clean(string s) => string.Concat(s.Select(c => char.IsControl(c) ? ' ' : c));

    private static string Value(string v) => v.All(c => c > 32 && c < 127 && !"()<>@,;:\\\"/[]?=".Contains(c) || c is '@' or '.' or '-' or '_' or '+')
        ? v
        : "\"" + Clean(v).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string Comment(string s) => Clean(s).Replace("\\", "/", StringComparison.Ordinal).Replace("(", "[", StringComparison.Ordinal).Replace(")", "]", StringComparison.Ordinal);

    /// <summary>Header blocks larger than this are copied as they are (the MX limits header size well below it).</summary>
    public const int MaxHeaderBytes = 1024 * 1024;

    /// <summary>
    /// Copies a message from <paramref name="source"/> (its current position) to <paramref name="target"/> without the
    /// Authentication-Results fields that claim our <paramref name="authServId"/> (RFC 8601 section 5: an MTA must delete
    /// such fields arriving from outside, they could only be forged). Other fields, their order and the body stay byte for byte.
    /// Fields named in <paramref name="alsoRemove"/> go too (fields only the receiving MTA may write, such as
    /// Original-Recipient, RFC 8098 2.3). Returns how many fields were removed.
    /// </summary>
    public static async Task<int> CopyWithoutForgedAsync(Stream source, Stream target, string authServId, CancellationToken ct,
        IReadOnlyCollection<string>? alsoRemove = null)
    {
        var head = new MemoryStream();
        var buffer = new byte[8192];
        var end = -1;
        while (end < 0 && head.Length < MaxHeaderBytes)
        {
            var n = await source.ReadAsync(buffer, ct);
            if (n == 0)
            {
                break;
            }

            head.Write(buffer, 0, n);
            end = HeaderEnd(head.GetBuffer().AsSpan(0, (int)head.Length));
        }

        if (end < 0 && head.Length >= MaxHeaderBytes)
        {
            await target.WriteAsync(head.GetBuffer().AsMemory(0, (int)head.Length), ct);
            await source.CopyToAsync(target, ct);
            return 0;
        }

        var headerLength = end < 0 ? (int)head.Length : end;
        var (kept, removed) = WithoutForged(head.GetBuffer().AsSpan(0, headerLength), authServId, alsoRemove ?? []);
        if (removed == 0)
        {
            await target.WriteAsync(head.GetBuffer().AsMemory(0, (int)head.Length), ct);
        }
        else
        {
            await target.WriteAsync(kept, ct);
            await target.WriteAsync(head.GetBuffer().AsMemory(headerLength, (int)head.Length - headerLength), ct);
        }

        await source.CopyToAsync(target, ct);
        return removed;
    }

    private static (byte[] Kept, int Removed) WithoutForged(ReadOnlySpan<byte> bytes, string authServId, IReadOnlyCollection<string> alsoRemove)
    {
        var headerLength = bytes.Length;
        var removed = 0;
        var kept = new MemoryStream(headerLength);
        var i = 0;
        while (i < headerLength)
        {
            // One field: its first line and every folded line after it.
            var start = i;
            do
            {
                var lf = bytes[i..headerLength].IndexOf((byte)'\n');
                i = lf < 0 ? headerLength : i + lf + 1;
            }
            while (i < headerLength && bytes[i] is (byte)' ' or (byte)'\t');

            var field = bytes[start..i];
            if (IsForged(field, authServId) || Named(field, alsoRemove))
            {
                removed++;
            }
            else
            {
                kept.Write(field);
            }
        }

        return (kept.ToArray(), removed);
    }

    /// <summary>Index just past the header block's last field line (the empty line starts there), or -1 when not seen yet.</summary>
    private static int HeaderEnd(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("\r\n"u8) || bytes.StartsWith("\n"u8))
        {
            return 0;
        }

        var crlf = bytes.IndexOf("\n\r\n"u8);
        var lf = bytes.IndexOf("\n\n"u8);
        var at = crlf < 0 ? lf : lf < 0 ? crlf : Math.Min(crlf, lf);
        return at < 0 ? -1 : at + 1;
    }

    private static bool Named(ReadOnlySpan<byte> field, IReadOnlyCollection<string> names)
    {
        var colon = field.IndexOf((byte)':');
        if (names.Count == 0 || colon <= 0)
        {
            return false;
        }

        var name = Encoding.ASCII.GetString(field[..colon]).TrimEnd(' ', '\t');
        return names.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsForged(ReadOnlySpan<byte> field, string authServId)
    {
        var colon = field.IndexOf((byte)':');
        if (colon <= 0 || !Encoding.ASCII.GetString(field[..colon]).TrimEnd(' ', '\t').Equals("Authentication-Results", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // authserv-id = value, after optional CFWS (RFC 8601 2.2); comments may nest.
        var value = Encoding.Latin1.GetString(field[(colon + 1)..]);
        var p = 0;
        var depth = 0;
        while (p < value.Length)
        {
            var c = value[p];
            if (depth > 0)
            {
                depth += c == '(' ? 1 : c == ')' ? -1 : 0;
                p += c == '\\' ? 2 : 1;
            }
            else if (c == '(')
            {
                depth = 1;
                p++;
            }
            else if (c is ' ' or '\t' or '\r' or '\n')
            {
                p++;
            }
            else
            {
                break;
            }
        }

        // A quoted-pair at the very end ("(c \\" as the last bytes, BDAT needs no final CRLF) steps past the end (BUG-159).
        p = Math.Min(p, value.Length);
        string id;
        if (p < value.Length && value[p] == '"')
        {
            var name = new StringBuilder();
            for (var q = p + 1; q < value.Length && value[q] != '"'; q++)
            {
                if (value[q] == '\\' && q + 1 < value.Length)
                {
                    q++; // a quoted-pair stands for its character
                }

                if (value[q] is not ('\r' or '\n'))
                {
                    name.Append(value[q]);
                }
            }

            id = name.ToString();
        }
        else
        {
            var q = p;
            while (q < value.Length && value[q] is not (';' or ' ' or '\t' or '\r' or '\n' or '('))
            {
                q++;
            }

            id = value[p..q];
        }

        return id.Equals(authServId, StringComparison.OrdinalIgnoreCase);
    }
}
