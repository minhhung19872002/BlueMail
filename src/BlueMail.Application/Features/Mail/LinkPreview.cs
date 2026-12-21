using System.Net;
using System.Text.RegularExpressions;
using BlueMail.Application.Common;
using BlueMail.Infrastructure.Net;
using FluentValidation;
using MediatR;
using StackExchange.Redis;

namespace BlueMail.Application.Features.Mail;

/// <summary>What Outlook's link preview shows of a page: its title, a description and the site.</summary>
public sealed record LinkPreviewDto(string Url, string Title, string? Description, string Site);

/// <summary>
/// Reads the preview of a page from its head: Open Graph (og:title, og:description, og:site_name), then &lt;title&gt; and
/// the description meta tag. Text only (no images, nothing the page runs); entities decoded, spaces collapsed, lengths cut.
/// </summary>
public static partial class LinkPreviewParser
{
    public const int MaxTitle = 200;
    public const int MaxDescription = 300;

    public static LinkPreviewDto? Parse(string html, Uri url)
    {
        var head = html;
        var end = head.IndexOf("</head", StringComparison.OrdinalIgnoreCase);
        if (end >= 0)
        {
            head = head[..end];
        }

        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in MetaTag().Matches(head))
        {
            string? key = null, content = null;
            foreach (Match a in Attribute().Matches(m.Value))
            {
                var name = a.Groups["n"].Value;
                var value = a.Groups["v1"].Success ? a.Groups["v1"].Value : a.Groups["v2"].Success ? a.Groups["v2"].Value : a.Groups["v3"].Value;
                if (name.Equals("property", StringComparison.OrdinalIgnoreCase) || name.Equals("name", StringComparison.OrdinalIgnoreCase))
                {
                    key ??= value;
                }
                else if (name.Equals("content", StringComparison.OrdinalIgnoreCase))
                {
                    content = value;
                }
            }

            if (key is not null && content is not null)
            {
                meta.TryAdd(key.Trim(), content);
            }
        }

        var title = Clean(meta.GetValueOrDefault("og:title"), MaxTitle) ?? Clean(meta.GetValueOrDefault("twitter:title"), MaxTitle)
                    ?? (TitleTag().Match(head) is { Success: true } t ? Clean(t.Groups[1].Value, MaxTitle) : null);
        if (title is null)
        {
            return null; // nothing worth a card
        }

        var description = Clean(meta.GetValueOrDefault("og:description"), MaxDescription) ?? Clean(meta.GetValueOrDefault("description"), MaxDescription);
        var site = Clean(meta.GetValueOrDefault("og:site_name"), 100) ?? url.IdnHost;
        return new LinkPreviewDto(url.AbsoluteUri, title, description, site);
    }

    private static string? Clean(string? s, int max)
    {
        if (s is null)
        {
            return null;
        }

        var text = Spaces().Replace(WebUtility.HtmlDecode(s), " ").Trim();
        text = new string(text.Where(c => !char.IsControl(c)).ToArray());
        if (text.Length == 0)
        {
            return null;
        }

        return text.Length > max ? text[..(max - 1)].TrimEnd() + "…" : text;
    }

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MetaTag();

    [GeneratedRegex(@"(?<n>[a-zA-Z:-]+)\s*=\s*(?:""(?<v1>[^""]*)""|'(?<v2>[^']*)'|(?<v3>[^\s>]+))", RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Attribute();

    [GeneratedRegex(@"<title\b[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TitleTag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

/// <summary>Outlook "Preview links in email": the preview of a link pasted into a message (null when the page has none).</summary>
public sealed record LinkPreviewQuery(string Url) : IRequest<LinkPreviewDto?>;

public sealed class LinkPreviewValidator : AbstractValidator<LinkPreviewQuery>
{
    public LinkPreviewValidator() =>
        RuleFor(x => x.Url).NotEmpty().MaximumLength(2048)
            .Must(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && SafeHttpFetcher.IsAllowedUrl(uri)).WithErrorCode("link_preview_url");
}

public sealed class LinkPreviewHandler(SafeHttpFetcher fetcher, ICurrentUser me, IConnectionMultiplexer valkey) : IRequestHandler<LinkPreviewQuery, LinkPreviewDto?>
{
    /// <summary>Pages one person has BlueMail fetch in an hour: a preview is made when a link is pasted while writing, so far fewer
    /// are needed; without a bound anyone signed in could have BlueMail send GETs to any site at the API's rate (BUG-348).</summary>
    public const int MaxPerHour = 60;

    public async Task<LinkPreviewDto?> Handle(LinkPreviewQuery q, CancellationToken ct)
    {
        await HourlyBudget.TakeAsync(valkey, "linkpreview", me.TenantId, me.UserId, MaxPerHour);
        try
        {
            var page = await fetcher.FetchPageAsync(q.Url, ct);
            // The card links to what was pasted; the page's own address is only used to name the site.
            return LinkPreviewParser.Parse(page.Html, page.Url) is { } p ? p with { Url = q.Url } : null;
        }
        catch (FetchException)
        {
            return null; // blocked, missing or not a page: no preview, the link stays as it is
        }
    }
}
