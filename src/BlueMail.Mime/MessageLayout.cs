using System.Buffers;
using System.Net;
using System.Text;

namespace BlueMail.Mime;

/// <summary>
/// What of a message is its text and what is a file, by the algorithm of RFC 8621 4.1.4 (JMAP htmlBody / textBody / attachments).
/// Only the first text part used to be shown, and whatever the sender's program marked "inline" was taken for something the text
/// shows: Apple Mail marks every picture and PDF so, and writes text after them. The reader saw neither, nor a paper clip
/// (BUG-669, BUG-670). Pictures, sound and films are always files here; <see cref="Files"/> says which the HTML shows itself.
/// </summary>
public sealed class MessageLayout
{
    /// <summary>Text parts shown one after the other; a message may hold 10 000. The rest are files, so nothing is unseen.</summary>
    public const int MaxTextParts = 100;

    private static readonly SearchValues<char> EndOfUrl = SearchValues.Create("\"'<> \t\r\n)");

    private readonly List<MimeEntity> _html = [];
    private readonly List<MimeEntity> _text = [];
    private readonly List<MimeEntity> _files = [];

    public MessageLayout(MimeMessage message)
    {
        var root = message.Root;
        Walk(root.IsMessage ? root.Children : [root], "mixed", inAlternative: false, _html, _text);
    }

    /// <summary>The parts to show as HTML, in order: text/html, and text/plain where there is no HTML of it.</summary>
    public IReadOnlyList<MimeEntity> Html => _html;

    /// <summary>The parts to show as plain text, in order: text/plain, and text/html where there is no plain text of it.</summary>
    public IReadOnlyList<MimeEntity> Text => _text;

    /// <summary>The body as text, from at most <paramref name="maxBytes"/> of its parts.</summary>
    public string BodyText(Stream source, long maxBytes) =>
        Join(_text, source, maxBytes, "\n", (e, s) => e.MediaType == "text/html" ? HtmlToText.Convert(s) : s);

    /// <summary>The body as HTML, or null when the message has none.</summary>
    public string? BodyHtml(Stream source, long maxBytes) => _html.Any(e => e.MediaType == "text/html")
        ? Join(_html, source, maxBytes, "\n", (e, s) => e.MediaType == "text/html" ? s
            : "<pre style=\"white-space:pre-wrap;font-family:inherit\">" + WebUtility.HtmlEncode(s) + "</pre>")
        : null;

    /// <summary>True when the sender wrote plain text (not only HTML).</summary>
    public bool HasPlainText => _text.Any(e => e.MediaType == "text/plain");

    /// <summary>
    /// The files, in order. Embedded: the reader sees it in the text already (a picture the HTML shows by its Content-ID) or it is
    /// the S/MIME layer, shown as a seal or a lock.
    /// </summary>
    public IReadOnlyList<(MimeEntity Part, bool Embedded)> Files(Stream source, long maxBytes)
    {
        static bool Picture(MimeEntity e) => e.ContentId is not null && e.ContentDisposition?.Value != "attachment" && e.MediaType.StartsWith("image/", StringComparison.Ordinal);
        HashSet<string> shown = [];
        if (_files.Any(Picture))
        {
            try
            {
                shown = ContentIds(BodyHtml(source, maxBytes) ?? "");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException)
            {
                // unreadable HTML shows nothing: its pictures are listed
            }
        }

        return [.. _files.Select(e => (e, IsSmimeLayer(e) || (Picture(e) && shown.Contains(e.ContentId!))))];
    }

    /// <summary>The Content-IDs an HTML text refers to (RFC 2392 cid: URLs), decoded.</summary>
    public static HashSet<string> ContentIds(string html)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var at = html.IndexOf("cid:", StringComparison.OrdinalIgnoreCase); at >= 0; at = html.IndexOf("cid:", at, StringComparison.OrdinalIgnoreCase))
        {
            at += 4;
            var length = html.AsSpan(at).IndexOfAny(EndOfUrl);
            var id = length < 0 ? html[at..] : html.Substring(at, length);
            if (id.Length is > 0 and <= 998)
            {
                found.Add(WebUtility.UrlDecode(WebUtility.HtmlDecode(id)));
                found.Add(WebUtility.HtmlDecode(id)); // some write a "+" of the id as it is
            }
        }

        return found;
    }

    private static string Join(List<MimeEntity> parts, Stream source, long maxBytes, string between, Func<MimeEntity, string, string> convert)
    {
        if (parts.Count == 1)
        {
            return convert(parts[0], parts[0].ReadText(source, maxBytes));
        }

        var sb = new StringBuilder();
        var left = maxBytes;
        foreach (var e in parts)
        {
            if (left <= 0)
            {
                break;
            }

            sb.Append(sb.Length > 0 && sb[^1] != '\n' ? between : "").Append(convert(e, e.ReadText(source, left)));
            left -= Math.Max(e.BodyLength, 1);
        }

        return sb.ToString();
    }

    private void Walk(IReadOnlyList<MimeEntity> parts, string kind, bool inAlternative, List<MimeEntity>? html, List<MimeEntity>? text)
    {
        int htmlBefore = html?.Count ?? -1, textBefore = text?.Count ?? -1;
        for (var i = 0; i < parts.Count; i++)
        {
            var e = parts[i];
            if (e.IsMessage)
            {
                _files.Add(e); // a whole message: what is in it is not this message's
                continue;
            }

            if (e.IsMultipart)
            {
                var sub = e.MediaType["multipart/".Length..];
                Walk(e.Children, sub, inAlternative || sub == "alternative", html, text);
                continue;
            }

            // Without a boundary, or one that never comes, a multipart is one text: nothing else says what is in it.
            var broken = e.MediaType.StartsWith("multipart/", StringComparison.Ordinal);
            if (broken && e.BodyLength == 0)
            {
                continue;
            }

            var isText = broken || e.MediaType is "text/plain" or "text/html";
            if (isText && e.ContentDisposition?.Value != "attachment" && (i == 0 || (kind != "related" && e.FileName is null))
                && _html.Count < MaxTextParts && _text.Count < MaxTextParts)
            {
                var plain = e.MediaType != "text/html";
                if (kind == "alternative")
                {
                    (plain ? text : html)?.Add(e);
                    continue;
                }

                if (inAlternative)
                {
                    // Within one choice of an alternative: the rest of it belongs to that choice only.
                    html = plain ? null : html;
                    text = plain ? text : null;
                }

                text?.Add(e);
                html?.Add(e);
                continue;
            }

            if (isText || IsFile(e, kind))
            {
                _files.Add(e);
            }
        }

        if (kind == "alternative" && html is not null && text is not null)
        {
            // Only one of the two forms was there: it stands for the other as well.
            if (textBefore == text.Count && htmlBefore != html.Count)
            {
                text.AddRange(html.Skip(htmlBefore).ToList());
            }
            else if (htmlBefore == html.Count && textBefore != text.Count)
            {
                html.AddRange(text.Skip(textBefore).ToList());
            }
        }
    }

    private static bool IsFile(MimeEntity e, string kind)
    {
        if (e.ContentDisposition?.Value == "attachment")
        {
            return true;
        }

        var type = e.MediaType;
        if (type is "text/calendar" or "text/x-amp-html" or "application/pgp-encrypted")
        {
            return false; // another form of the text (an invitation has its own card), or a control part
        }

        // Whatever else is there without a name (text/csv, text/markdown, a message in base64) is a file as well: it is shown nowhere else.
        // The parts of a report that are for programs say what its text says.
        return e.FileName is not null || (kind != "alternative" && type is not ("message/delivery-status" or "message/global-delivery-status"
            or "message/disposition-notification" or "message/global-disposition-notification" or "message/feedback-report"
            or "text/rfc822-headers" or "message/global-headers"));
    }

    /// <summary>
    /// The S/MIME signature (smime.p7s) and the signed or encrypted body (smime.p7m) are not files for the reader (Outlook shows
    /// a lock or a seal instead).
    /// </summary>
    private static bool IsSmimeLayer(MimeEntity e) =>
        e.MediaType is "application/pkcs7-signature" or "application/x-pkcs7-signature" or "application/pkcs7-mime" or "application/x-pkcs7-mime"
        || (e.MediaType == "application/octet-stream" && e.FileName is { } n
            && (n.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".p7s", StringComparison.OrdinalIgnoreCase)));
}
