using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using BlueID.AspNetCore;
using BlueMail.Application.Common;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Me;

// The organisation's messages to its people (P-MAIL-25, BlueAdmin contract 2.6), with the same launcher.read token as the app tiles.
// BlueAdmin decides who sees what and remembers what was closed; BlueMail keeps neither. Like the tiles they are an extra: anything
// wrong there shows no message, never an error.

/// <summary>Plain text throughout; the button is there with both its parts or not at all.</summary>
public sealed record OrgMessageDto(string Id, string Title, string Body, string? ButtonText, string? ButtonUrl, bool Urgent, DateTimeOffset? EndAt);

public sealed record OrgMessagesDto(IReadOnlyList<OrgMessageDto> Items);

public sealed record GetOrgMessagesQuery(string Locale, string UserAccessToken) : IRequest<OrgMessagesDto>;

/// <param name="Event">SHOWN, CLICKED or DISMISSED.</param>
public sealed record ReportOrgMessageCommand(string Id, string Event, string UserAccessToken) : IRequest<Unit>;

public sealed class ReportOrgMessageValidator : AbstractValidator<ReportOrgMessageCommand>
{
    private static readonly string[] Events = ["SHOWN", "CLICKED", "DISMISSED"];

    public ReportOrgMessageValidator()
    {
        RuleFor(x => x.Id).NotEmpty().WithErrorCode(ValidationCodes.Required).MaximumLength(100).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Event).Must(Events.Contains).WithErrorCode(ValidationCodes.InvalidFormat);
    }
}

public sealed class OrgMessages(LauncherTileSource admin, LauncherTiles tokens, ILogger<OrgMessages> log)
{
    /// <summary>BlueAdmin's own limit (contract 2.6); more is ignored.</summary>
    public const int MaxMessages = 5;

    public async Task<IReadOnlyList<OrgMessageDto>> ListAsync(string locale, string userAccessToken, CancellationToken ct)
    {
        var language = locale.StartsWith("vi", StringComparison.OrdinalIgnoreCase) ? "vi" : "en";
        return await AskAsync(HttpMethod.Get, "/api/launcher/messages?product=MAIL&locale=" + language, null, userAccessToken, async (res, c) =>
        {
            res.EnsureSuccessStatusCode();
            await using var body = await res.Content.ReadAsStreamAsync(c);
            using var doc = await JsonDocument.ParseAsync(body, cancellationToken: c);
            return Read(doc.RootElement, DateTimeOffset.UtcNow);
        }, ct) ?? [];
    }

    /// <summary>Told once and not again: an event that does not arrive is lost (contract 2.6), and a message deleted since is no matter.</summary>
    public async Task ReportAsync(string id, string what, string userAccessToken, CancellationToken ct) =>
        await AskAsync<object>(HttpMethod.Post, $"/api/launcher/messages/{Uri.EscapeDataString(id)}/events", new { product = "MAIL", @event = what }, userAccessToken, (res, _) =>
        {
            if (!res.IsSuccessStatusCode)
            {
                log.LogInformation("BlueAdmin did not take the event {Event} of an organisation message ({Status})", what, (int)res.StatusCode);
            }

            return Task.FromResult<object?>(null);
        }, ct);

    private async Task<T?> AskAsync<T>(HttpMethod method, string path, object? body, string userAccessToken, Func<HttpResponseMessage, CancellationToken, Task<T?>> read,
        CancellationToken ct) where T : class
    {
        if (!admin.Enabled)
        {
            return null;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LauncherTileSource.Timeout);
        try
        {
            if (await tokens.TokenAsync(userAccessToken, limit.Token) is not { } bearer)
            {
                return null;
            }

            using var req = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            using var res = await admin.SendAsync(req, bearer, limit.Token);
            return await read(res, limit.Token);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or InvalidOperationException or BlueIdException
                                    || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            log.LogWarning(e, "BlueAdmin's organisation messages could not be reached");
            return null;
        }
    }

    /// <summary>BlueAdmin's answer, not trusted further than the page needs: https buttons only, nothing that is over, bounded texts.</summary>
    public static IReadOnlyList<OrgMessageDto> Read(JsonElement root, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("BlueAdmin's messages answer has no items.");
        }

        var list = new List<OrgMessageDto>();
        foreach (var i in items.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
        {
            // Longer than BlueAdmin allows (60, 300 and 30 characters) is not a message of BlueAdmin's.
            if (LauncherTileSource.Text(i, "id") is not { Length: <= 100 } id || LauncherTileSource.Text(i, "title") is not { Length: <= 200 } title
                || (LauncherTileSource.Text(i, "body") ?? "") is not { Length: <= 1000 } text)
            {
                continue;
            }

            var end = DateTimeOffset.TryParse(LauncherTileSource.Text(i, "endAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e) ? e : (DateTimeOffset?)null;
            if (end <= now)
            {
                continue;
            }

            var (label, url) = (LauncherTileSource.Text(i, "buttonText"), LauncherTileSource.Text(i, "buttonUrl"));
            var button = label is { Length: <= 100 } && LauncherTileSource.IsHttps(url);
            list.Add(new OrgMessageDto(id, title, text, button ? label : null, button ? url : null,
                i.TryGetProperty("urgent", out var u) && u.ValueKind == JsonValueKind.True, end));
            if (list.Count == MaxMessages)
            {
                break;
            }
        }

        return list;
    }
}

public sealed class GetOrgMessagesHandler(OrgMessages messages) : IRequestHandler<GetOrgMessagesQuery, OrgMessagesDto>
{
    public async Task<OrgMessagesDto> Handle(GetOrgMessagesQuery q, CancellationToken ct) => new(await messages.ListAsync(q.Locale, q.UserAccessToken, ct));
}

public sealed class ReportOrgMessageHandler(OrgMessages messages) : IRequestHandler<ReportOrgMessageCommand, Unit>
{
    public async Task<Unit> Handle(ReportOrgMessageCommand c, CancellationToken ct)
    {
        await messages.ReportAsync(c.Id, c.Event, c.UserAccessToken, ct);
        return Unit.Value;
    }
}
