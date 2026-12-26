using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Ganss.Xss;

namespace BlueMail.Application.Features.Mail;

public sealed record SanitizedHtml(string Html, bool HasRemoteImages, bool RemoteImagesShown);

/// <summary>
/// Incoming HTML (PROMPT 6.3): HtmlSanitizer on the server removes scripts, event handlers, javascript:, forms,
/// meta refresh, CSS expression() and every CSS url(). Then:
/// - cid: images point to signed internal URLs;
/// - remote images are blocked (src moved to data-bm-blocked) unless the reader allowed them, in which case they go
///   through the image proxy;
/// - links open in a new tab with rel="noopener noreferrer", and a link whose text shows a different host than its
///   target gets a warning title.
/// The page is then wrapped in a document with a strict CSP for an iframe sandbox without allow-scripts and
/// without allow-same-origin.
/// </summary>
public static partial class MailHtml
{
    private static readonly string[] Forbidden =
        ["script", "style", "form", "input", "button", "select", "textarea", "option", "iframe", "frame", "frameset", "object", "embed", "applet",
         "meta", "link", "base", "svg", "math", "template", "audio", "video", "source", "track", "portal", "dialog"];

    private static HtmlSanitizer Create()
    {
        var s = new HtmlSanitizer();
        foreach (var tag in Forbidden)
        {
            s.AllowedTags.Remove(tag);
        }

        s.AllowedSchemes.Clear();
        foreach (var scheme in new[] { "http", "https", "mailto", "cid", "data", "tel" })
        {
            s.AllowedSchemes.Add(scheme);
        }

        s.AllowedAttributes.Add("bgcolor");
        s.AllowedAttributes.Add("background"); // dropped below: a URL fetch
        s.AllowedAtRules.Clear();
        s.AllowDataAttributes = false;
        return s;
    }

    /// <summary>Deeper HTML is shown as text: the parser is quadratic in depth (100 000 levels took two minutes, BUG-171).</summary>
    public const int MaxNesting = 2000;

    private static readonly HashSet<string> NoDepth = new(StringComparer.OrdinalIgnoreCase)
    {
        // Void elements, and elements whose next sibling closes them (an unclosed <p> or <td> is not one level deeper).
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
        "p", "li", "td", "th", "tr", "option", "dt", "dd",
    };

    /// <summary>An upper estimate of the tag nesting, in one pass.</summary>
    internal static int EstimatedDepth(string html)
    {
        int depth = 0, max = 0;
        var gt = -1;
        for (var i = html.IndexOf('<'); i >= 0 && i < html.Length - 1; i = html.IndexOf('<', i + 1))
        {
            if (html[i + 1] is '!' or '?')
            {
                continue; // comments, <!doctype>, <?xml>: no level
            }

            var closing = html[i + 1] == '/';
            var start = closing ? i + 2 : i + 1;
            var end = start;
            while (end < html.Length && char.IsAsciiLetterOrDigit(html[end]))
            {
                end++;
            }

            if (end == start || NoDepth.Contains(html[start..end]))
            {
                continue;
            }

            if (gt < end)
            {
                gt = html.IndexOf('>', end) is var found && found < 0 ? int.MaxValue : found; // looked for once, not per tag (BUG-481)
            }

            if (closing)
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (gt == int.MaxValue || html[gt - 1] != '/')
            {
                max = Math.Max(max, ++depth);
            }
        }

        return max;
    }

    /// <summary>
    /// The beginning of <paramref name="text"/> up to <paramref name="max"/> characters, cut before the last tag that would be split
    /// (the cleaner closes open elements); whether anything was cut.
    /// </summary>
    public static (string? Text, bool Clipped) Clip(string? text, int max)
    {
        if (text is null || text.Length <= max)
        {
            return (text, false);
        }

        var cut = text.LastIndexOf('<', max - 1);
        if (cut <= max / 2 || text.IndexOf('>', cut) is var close && close >= 0 && close < max)
        {
            cut = max; // no tag open at the end (or none near it): cut at the limit
        }

        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return (text[..cut], true);
    }

    public static SanitizedHtml Sanitize(string html, Func<string, string?> cidUrl, Func<string, string> proxyUrl, bool showRemote)
    {
        if (EstimatedDepth(html) > MaxNesting)
        {
            html = "<pre>" + WebUtility.HtmlEncode(BlueMail.Mime.HtmlToText.Convert(html)) + "</pre>";
        }

        var sanitizer = Create();
        var hasRemote = false;
        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is not IElement el)
            {
                return;
            }

            el.RemoveAttribute("background");
            if (el.GetAttribute("style") is { } style
                && (style.Contains("url(", StringComparison.OrdinalIgnoreCase) || style.Contains("image-set", StringComparison.OrdinalIgnoreCase)))
            {
                el.SetAttribute("style", CssUrl().Replace(WithoutImageSets(style), ""));
            }

            switch (el.LocalName)
            {
                case "img":
                    var src = el.GetAttribute("src") ?? "";
                    el.RemoveAttribute("srcset");
                    if (src.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
                    {
                        // UrlDecode makes a space of "+", which in an id is only itself (RFC 2392).
                        var url = cidUrl(WebUtility.UrlDecode(src[4..]).Trim('<', '>')) ?? cidUrl(Uri.UnescapeDataString(src[4..]).Trim('<', '>'));
                        if (url is null)
                        {
                            el.RemoveAttribute("src");
                        }
                        else
                        {
                            el.SetAttribute("src", url);
                        }
                    }
                    else if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && !src.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase))
                    {
                        // inline images are kept
                    }
                    else if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        hasRemote = true;
                        if (showRemote)
                        {
                            el.SetAttribute("src", proxyUrl(src));
                        }
                        else
                        {
                            el.RemoveAttribute("src");
                            el.SetAttribute("alt", el.GetAttribute("alt") ?? "");
                            el.ClassList.Add("bm-blocked-image");
                        }
                    }
                    else
                    {
                        el.RemoveAttribute("src");
                    }

                    break;
                case "a":
                    var href = el.GetAttribute("href");
                    if (href is null)
                    {
                        break;
                    }

                    if (href.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
                    {
                        el.RemoveAttribute("href");
                        break;
                    }

                    el.SetAttribute("target", "_blank");
                    el.SetAttribute("rel", "noopener noreferrer");
                    if (LooksDeceptive(el.TextContent, href))
                    {
                        el.SetAttribute("title", "⚠ " + href);
                        el.ClassList.Add("bm-link-mismatch");
                    }
                    else
                    {
                        el.SetAttribute("title", href);
                    }

                    break;
            }
        };

        var clean = Write(sanitizer.SanitizeDom(html).Body, sanitizer.OutputFormatter);
        return new SanitizedHtml(clean, hasRemote, showRemote && hasRemote);
    }

    /// <summary>
    /// The content of an element, written tag by tag with the cleaner's own formatter. The library's writer looks for each node's
    /// next sibling from the first one: 80 000 elements side by side took eight seconds each time the message was opened (BUG-481).
    /// </summary>
    internal static string Write(INode? root, AngleSharp.IMarkupFormatter formatter)
    {
        var sb = new StringBuilder();
        var open = new Stack<(INode Node, int Next)>();
        if (root is not null)
        {
            open.Push((root, 0));
        }

        while (open.TryPop(out var at))
        {
            if (at.Next >= at.Node.ChildNodes.Length)
            {
                if (at.Node != root && at.Node is IElement done)
                {
                    sb.Append(formatter.CloseTag(done, false));
                }

                continue;
            }

            open.Push((at.Node, at.Next + 1));
            switch (at.Node.ChildNodes[at.Next])
            {
                case IElement el:
                    var empty = el.Flags.HasFlag(NodeFlags.SelfClosing);
                    sb.Append(formatter.OpenTag(el, empty));
                    if (empty)
                    {
                        sb.Append(formatter.CloseTag(el, true));
                        break;
                    }

                    if (el.Flags.HasFlag(NodeFlags.LineTolerance) && el.FirstChild is IText { Data: ['\n', ..] })
                    {
                        sb.Append('\n'); // the parser drops one line break at the start of <pre>
                    }

                    open.Push((el, 0));
                    break;
                case IText text:
                    sb.Append(formatter.Text(text));
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>The visible text names a host (or is a URL) different from the real target host.</summary>
    public static bool LooksDeceptive(string text, string href)
    {
        if (!Uri.TryCreate(href, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https"))
        {
            return false;
        }

        var m = HostInText().Match(text.Trim());
        if (!m.Success)
        {
            return false;
        }

        var shown = m.Groups["host"].Value.TrimEnd('.').ToLowerInvariant();
        if (BlueMail.Antispam.SpamRules.IsFileName(shown))
        {
            return false;
        }

        string real;
        try
        {
            real = target.IdnHost.ToLowerInvariant();
        }
        catch (UriFormatException)
        {
            return true; // a host no browser can resolve as written, under text naming another: mark it, never fail the message
        }

        var shownAscii = shown;
        try
        {
            shownAscii = new System.Globalization.IdnMapping().GetAscii(shown);
        }
        catch (ArgumentException)
        {
        }

        return !(real == shownAscii || real.EndsWith("." + shownAscii, StringComparison.Ordinal));
    }

    /// <summary>A full HTML document for iframe srcdoc. CSP allows images only from BlueMail itself and data:.</summary>
    public static string Document(string body, string allowedImageOrigin, bool rtl) =>
        "<!doctype html><html" + (rtl ? " dir=\"rtl\"" : "") + "><head><meta charset=\"utf-8\">"
        + "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src " + allowedImageOrigin
        + " data:; style-src 'unsafe-inline'; font-src data:; form-action 'none'; base-uri 'none'\">"
        + "<meta name=\"referrer\" content=\"no-referrer\">"
        + "<style>body{margin:0;padding:8px;font-family:system-ui,-apple-system,'Segoe UI',Roboto,'Noto Sans',sans-serif;overflow-wrap:anywhere}"
        + "img{max-width:100%;height:auto}.bm-blocked-image{display:inline-block;min-width:16px;min-height:16px;background:#e8eaed}"
        + ".bm-link-mismatch{outline:1px dashed #d93025}pre{white-space:pre-wrap}</style></head><body>"
        + body + "</body></html>";

    /// <summary>
    /// Removes image-set(...) and -webkit-image-set(...) whole: they load images named by plain strings, not only url() (BUG-183).
    /// Parentheses inside are counted; an unclosed one runs to the end.
    /// </summary>
    internal static string WithoutImageSets(string css)
    {
        var sb = new StringBuilder(css.Length);
        var i = 0;
        while (i < css.Length)
        {
            var at = css.IndexOf("image-set", i, StringComparison.OrdinalIgnoreCase);
            var open = at < 0 ? -1 : at + 9;
            while (open >= 0 && open < css.Length && char.IsWhiteSpace(css[open]))
            {
                open++; // only spaces may stand between the name and "(": no scan to the end per name
            }

            if (at < 0 || open >= css.Length || css[open] != '(')
            {
                sb.Append(css, i, (at < 0 ? css.Length : at + 9) - i);
                i = at < 0 ? css.Length : at + 9;
                continue;
            }

            sb.Append(css, i, at - i);
            var depth = 0;
            var j = open;
            for (; j < css.Length; j++)
            {
                if (css[j] == '(')
                {
                    depth++;
                }
                else if (css[j] == ')' && --depth == 0)
                {
                    j++;
                    break;
                }
            }

            i = j;
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"url\s*\([^)]*\)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex CssUrl();

    [GeneratedRegex(@"^(?:https?://)?(?:www\.)?(?<host>(?:[\p{L}\p{N}-]+\.)+[\p{L}]{2,63})(?:[/:?#]\S*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex HostInText();
}
