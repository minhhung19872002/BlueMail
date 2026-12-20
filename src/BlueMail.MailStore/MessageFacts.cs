using System.Text.Json;
using BlueMail.Mime;

namespace BlueMail.MailStore;

/// <summary>One MIME part as stored in mail.messages.mime_structure (offsets allow fetching one part by range).</summary>
public sealed record PartInfo(string Path, string Type, string? Charset, string? Encoding, string? FileName, string? ContentId,
    bool Inline, bool Attachment, long BodyOffset, long BodyLength);

public sealed record AttachmentFact(string PartPath, string? FileName, string ContentType, long Size, string? ContentId, bool Inline);

/// <summary>Everything the store keeps about a message, computed once from the raw content (PROMPT 2.5).</summary>
public sealed record MessageFacts(
    string? RfcMessageId, string? InReplyTo, IReadOnlyList<string> References, string? Subject, string NormalizedSubject, bool SubjectHadPrefix,
    MailboxAddress? From, IReadOnlyList<MailboxAddress> To, IReadOnlyList<MailboxAddress> Cc, IReadOnlyList<MailboxAddress> Bcc,
    IReadOnlyList<MailboxAddress> ReplyTo, DateTimeOffset? Date, string Snippet, string BodyText, bool HasAttachments,
    IReadOnlyList<PartInfo> Parts, IReadOnlyList<AttachmentFact> Attachments, string? ListId, string? ListUnsubscribe, string? ListUnsubscribePost,
    bool AutoSubmitted, bool Bulk, long Size, short Priority = MessagePriority.Normal, string? DispositionNotificationTo = null,
    IReadOnlyList<string>? VotingOptions = null, string? Sensitivity = null, DateTimeOffset? ExpiresAt = null, string? FlagRequest = null,
    DateTimeOffset? ReplyBy = null, string? ToGroup = null, string? CcGroup = null)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Outlook "Flag for Recipients" (X-Message-Flag): the flag text, trimmed to 100 characters; null when absent.</summary>
    public static string? FlagRequestText(string? header) =>
        SearchText.Clean(header)?.Trim() is { Length: > 0 } f ? (f.Length > 100 ? f[..100] : f) : null;

    private static string? Group(string? name) => SearchText.Clean(name) is { Length: > 0 } g ? (g.Length > 200 ? g[..200] : g) : null;

    /// <summary>Decoded bytes of the body read for its text: enough for the indexed characters, also from HTML.</summary>
    public const long MaxBodyTextBytes = 2L * 1024 * 1024;

    public static MessageFacts Extract(MimeMessage m, Stream source)
    {
        var subject = SearchText.Clean(m.Subject);
        var normalized = SubjectNormalizer.Normalize(subject, out var hadPrefix);
        string body;
        try
        {
            // Only the beginning is indexed (SearchText.MaxBodyChars): a body of 40 MB of HTML was decoded and converted whole, about
            // 320 MB at once in the MX (384 MiB) for one stranger's message (BUG-293).
            body = m.BodyText(source, MaxBodyTextBytes);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.DecoderFallbackException)
        {
            body = "";
        }

        body = SearchText.Clean(body) ?? "";
        var parts = new List<PartInfo>();
        var attachments = new List<AttachmentFact>();
        foreach (var e in m.Root.Walk())
        {
            parts.Add(new PartInfo(e.PartPath, e.MediaType, e.Charset, e.TransferEncoding, SearchText.Clean(e.FileName), SearchText.Clean(e.ContentId),
                e.IsInline, e.IsAttachment, e.BodyOffset, e.BodyLength));
        }

        // Files: an attached message counts as one file (.eml); what is inside it belongs to that message, not this one.
        foreach (var e in m.Root.WalkOwn())
        {
            if (e != m.Root && e.IsAttachedMessage)
            {
                attachments.Add(new AttachmentFact(e.PartPath, SearchText.Clean(e.FileName) ?? "message.eml", e.MediaType, e.BodyLength, null, false));
                continue;
            }

            var isFile = e.IsLeaf && (e.IsAttachment || (e.FileName is not null && !e.MediaType.StartsWith("text/", StringComparison.Ordinal))
                                      || (e.ContentId is not null && e.MediaType.StartsWith("image/", StringComparison.Ordinal)));
            if (isFile)
            {
                attachments.Add(new AttachmentFact(e.PartPath, SearchText.Clean(e.FileName), e.MediaType, e.BodyLength, SearchText.Clean(e.ContentId),
                    e.IsInline || (e.ContentId is not null && !e.IsAttachment) || IsSmimeLayer(e)));
            }
        }

        var precedence = m.Headers.Text("Precedence")?.ToLowerInvariant();
        var auto = m.Headers.Text("Auto-Submitted");
        return new MessageFacts(
            SearchText.Clean(m.MessageId), SearchText.Clean(m.InReplyTo), m.References.Select(r => SearchText.Clean(r)!).Take(100).ToList(),
            subject, normalized, hadPrefix,
            m.From.FirstOrDefault() is { } f ? Clean(f) : null, m.To.Select(Clean).ToList(), m.Cc.Select(Clean).ToList(), m.Bcc.Select(Clean).ToList(),
            m.ReplyTo.Select(Clean).ToList(), m.Date, SearchText.Snippet(body), body, attachments.Any(a => !a.Inline), parts, attachments,
            SearchText.Clean(m.Headers.Text("List-Id")), SearchText.Clean(m.Headers.Text("List-Unsubscribe")), SearchText.Clean(m.Headers.Text("List-Unsubscribe-Post")),
            auto is not null && !auto.Equals("no", StringComparison.OrdinalIgnoreCase), precedence is "bulk" or "list" or "junk", m.Length,
            MessagePriority.Of(m.Headers), ReadReceiptAddress(m), Voting.Parse(m.Headers.Text(Voting.Header)),
            MessageSensitivity.Parse(m.Headers.Text("Sensitivity")), DateParser.Parse(m.Headers.Text("Expires") ?? m.Headers.Text("Expiry-Date")),
            FlagRequestText(m.Headers.Text("X-Message-Flag")), DateParser.Parse(m.Headers.Text("Reply-By")),
            Group(m.FirstGroup("To")), Group(m.FirstGroup("Cc")));
    }

    /// <summary>
    /// The S/MIME signature (smime.p7s) and the signed or encrypted body (smime.p7m) are not files for the reader (Outlook shows
    /// a lock or a seal instead): kept as parts, they count as inline, so the message has no paper clip and no file chips.
    /// </summary>
    private static bool IsSmimeLayer(MimeEntity e) =>
        e.MediaType is "application/pkcs7-signature" or "application/x-pkcs7-signature" or "application/pkcs7-mime" or "application/x-pkcs7-mime"
        || (e.MediaType == "application/octet-stream" && e.FileName is { } n
            && (n.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".p7s", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Where the sender wants a read receipt (RFC 8098 2.1): the first Disposition-Notification-To address, never for a
    /// message that is itself a disposition notification (no MDN about an MDN). A request with a "required"
    /// Disposition-Notification-Options parameter is not offered: none is understood here, and RFC 8098 2.2 then allows
    /// only a "failed" MDN, which tells the sender nothing useful.
    /// </summary>
    private static string? ReadReceiptAddress(MimeMessage m)
    {
        if (m.Root.MediaType == "multipart/report"
            && string.Equals(m.Root.ContentType["report-type"], "disposition-notification", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (m.Headers["Disposition-Notification-Options"]?.Value() is { } options && RequiresUnknownOption(options))
        {
            return null;
        }

        var to = AddressParser.Parse(m.Headers["Disposition-Notification-To"]?.Value()).FirstOrDefault()?.Address;
        return to is null || to.Length > 320 || !to.Contains('@', StringComparison.Ordinal) ? null : SearchText.Clean(to);
    }

    /// <summary>"attr=importance, value…; …" (RFC 8098 2.2): true when any parameter's importance is "required".</summary>
    public static bool RequiresUnknownOption(string options) =>
        options.Split(';').Select(p => p.Split('=', 2)).Where(kv => kv.Length == 2)
            .Any(kv => kv[1].Split(',')[0].Trim().Equals("required", StringComparison.OrdinalIgnoreCase));

    private static MailboxAddress Clean(MailboxAddress a) => new(SearchText.Clean(a.Name), SearchText.Clean(a.Address)!);
}

/// <summary>
/// The sender's importance, as Outlook and Thunderbird write it: <c>Importance: high|normal|low</c> (RFC 2156),
/// <c>X-Priority: 1..5</c> (1-2 high, 4-5 low) and <c>Priority: urgent|non-urgent</c> (RFC 2156). The first one present wins.
/// </summary>
/// <summary>
/// Outlook "Use voting buttons": the choices a sender offers (Approve;Reject, Yes;No;Maybe…). Outlook carries them in
/// TNEF; BlueMail writes one header, so any client shows a normal message and BlueMail shows the buttons. A vote is a
/// plain reply whose subject starts with "Choice:", as Outlook's.
/// </summary>
public static class Voting
{
    public const string Header = "X-BlueMail-Voting";
    public const int MaxOptions = 6;
    public const int MaxLength = 40;

    /// <summary>Trimmed, distinct, without the separator, at most 6 of at most 40 characters; null when fewer than two remain.</summary>
    public static IReadOnlyList<string>? Normalize(IEnumerable<string?>? options)
    {
        var list = (options ?? []).Select(o => (o ?? "").Replace(";", "", StringComparison.Ordinal).Replace(":", "", StringComparison.Ordinal).Trim())
            .Where(o => o.Length > 0).Select(o => o.Length > MaxLength ? o[..MaxLength].Trim() : o)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxOptions).ToList();
        return list.Count >= 2 ? list : null;
    }

    public static IReadOnlyList<string>? Parse(string? header) => header is null ? null : Normalize(SearchText.Clean(header)?.Split(';'));

    public static string? Format(IReadOnlyList<string>? options) => Normalize(options) is { } list ? string.Join(';', list) : null;
}

public static class MessagePriority
{
    public const short High = 1;
    public const short Normal = 3;
    public const short Low = 5;

    public static short Of(HeaderList headers)
    {
        if (headers.Text("Importance")?.Trim().ToLowerInvariant() is { } importance)
        {
            return importance switch { "high" => High, "low" => Low, _ => Normal };
        }

        if (headers.Text("X-Priority")?.Trim() is { Length: > 0 } x && x[0] is >= '1' and <= '5')
        {
            return x[0] switch { '1' or '2' => High, '4' or '5' => Low, _ => Normal };
        }

        return headers.Text("Priority")?.Trim().ToLowerInvariant() switch { "urgent" => High, "non-urgent" => Low, _ => Normal };
    }

    /// <summary>Headers for a message we write (high/low only; normal writes nothing, like Outlook).</summary>
    public static IEnumerable<(string Name, string Value)> Headers(short priority) => priority switch
    {
        High => [("Importance", "high"), ("X-Priority", "1 (Highest)")],
        Low => [("Importance", "low"), ("X-Priority", "5 (Lowest)")],
        _ => [],
    };
}

/// <summary>Outlook "Pin": a pinned conversation stays at the top of its folder. Stored as an IMAP keyword so mail programs keep it.</summary>
public static class Pinning
{
    public const string Keyword = "$Pinned";
}

public static class ReadReceipts
{
    /// <summary>IMAP keyword of RFC 3503: an MDN was sent (or declined) for this message, so no client asks again.</summary>
    public const string SentKeyword = "$MDNSent";
}

/// <summary>
/// Outlook "Sensitivity" (RFC 2156 / RFC 4021 header): personal, private or confidential ("Company-Confidential"); null for
/// normal or anything else.
/// </summary>
public static class MessageSensitivity
{
    public const string Personal = "personal";
    public const string Private = "private";
    public const string Confidential = "confidential";

    public static string? Parse(string? header) => header?.Trim().ToLowerInvariant() switch
    {
        "personal" => Personal,
        "private" => Private,
        "company-confidential" or "confidential" => Confidential,
        _ => null,
    };

    /// <summary>The header value to write, or null for normal.</summary>
    public static string? Header(string? value) => Parse(value) switch
    {
        Personal => "Personal",
        Private => "Private",
        Confidential => "Company-Confidential",
        _ => null,
    };
}

