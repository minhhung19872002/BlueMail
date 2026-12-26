using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueID.AspNetCore;
using BlueMail.Domain.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.BlueId;

/// <summary>
/// Contract 1.82 (10, 13.55) <c>POST /internal/v1/mail/returns</c>: BlueID hands its mail (invitations, password resets) to our
/// submission port and saw it as sent, also when the receiver refused it afterwards. Told are only messages given up for good
/// (refused, out of time, or a bounce that came later) whose envelope sender is one of BlueID's own addresses
/// (<c>BM_BLUEID_MAIL_SENDERS</c>; none configured: nothing is sent). Never the subject or the text.
/// The queue rows themselves say what is still to be told, so a restart or BlueID being away loses nothing.
/// </summary>
public sealed class BlueIdMailReturns(BlueMailDbContext db, IHttpClientFactory http, BlueIdTokenClient tokens, BlueIdSettings settings,
    ILogger<BlueIdMailReturns> log)
{
    public const string Scope = "internal.mail.returns";

    /// <summary>BlueID remembers its mail this long; an older return would only be "not found".</summary>
    public static readonly TimeSpan Remembered = TimeSpan.FromDays(30);

    public const int Batch = 200;
    public const int MaxReason = 500;

    /// <summary>Tells what is to be told. Stops at the first answer that may be different later; the next run goes on from there.</summary>
    /// <returns>How many returns BlueID answered for good.</returns>
    public async Task<int> SendAsync(CancellationToken ct)
    {
        if (settings.MailSenders.Count == 0)
        {
            return 0;
        }

        var since = DateTimeOffset.UtcNow - Remembered;
        var senders = settings.MailSenders.ToArray();
        var due = await (from r in db.OutboundRecipients.IgnoreQueryFilters().AsNoTracking()
                         join m in db.OutboundMessages.IgnoreQueryFilters().AsNoTracking() on r.OutboundMessageId equals m.Id
                         where m.CreatedAt > since && m.RfcMessageId != null && !m.IsNotification && senders.Contains(m.EnvelopeFrom.ToLower())
                             && r.ReturnToldAt == null && (r.Status == RecipientDeliveryStatus.Bounced || r.Status == RecipientDeliveryStatus.Expired)
                         orderby r.Id
                         select new { r.Id, r.Rcpt, r.Status, r.LastResponse, r.DsnSentAt, m.RfcMessageId }).Take(Batch).ToListAsync(ct);
        if (due.Count == 0)
        {
            return 0;
        }

        var told = 0;
        try
        {
            var token = await tokens.GetAsync(settings.Issuer.TrimEnd('/') + "/directory", Scope, ct);
            using var client = http.CreateClient(BlueIdDefaults.HttpClient);
            foreach (var r in due)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, settings.Issuer + "internal/v1/mail/returns")
                {
                    Content = JsonContent.Create(new
                    {
                        messageId = r.RfcMessageId, recipient = r.Rcpt, status = StatusOf(r.LastResponse, r.Status),
                        reason = r.LastResponse is { } reason ? TextCut.At(reason, MaxReason) : null, occurredAt = r.DsnSentAt,
                    }),
                };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                using var response = await client.SendAsync(request, ct);
                if (!await IsFinalAsync(response, ct))
                {
                    log.LogWarning("BlueID mail/returns answered {Status}; the next run tries again", (int)response.StatusCode);
                    break;
                }

                await db.OutboundRecipients.IgnoreQueryFilters().Where(x => x.Id == r.Id)
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.ReturnToldAt, DateTimeOffset.UtcNow), ct);
                told++;
            }
        }
        // BlueID away, or a client not granted the scope yet (its token client then throws these too, as in BlueIdLegalHolds)
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException or BlueIdException && !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "Could not tell BlueID about returned mail; the next run tries again");
        }

        return told;
    }

    /// <summary>
    /// Recorded, or an answer that will not change: mail BlueID does not know, or a report it cannot read. A 404 without the code
    /// is a BlueID older than 1.82, and 401/403 are settings to be put right: those wait.
    /// </summary>
    private async Task<bool> IsFinalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return HasCode(await response.Content.ReadAsStringAsync(ct), "mail_not_found");
        }

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            log.LogError("BlueID cannot read a report of returned mail ({Status}); it is not sent again", (int)response.StatusCode);
            return true;
        }

        return false;
    }

    /// <summary>{ "success": false, "errors": [ { "code": … } ] }.</summary>
    public static bool HasCode(string json, string code)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
                && errors.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() == code);
        }
        catch (JsonException)
        {
            return false; // a proxy's page
        }
    }

    /// <summary>The RFC 3463 code: 4.4.7 when time ran out, the receiver's own ("550 5.4.1 …", "5.1.1 (late bounce) …"), else 5.0.0.</summary>
    public static string StatusOf(string? response, RecipientDeliveryStatus status)
    {
        if (status == RecipientDeliveryStatus.Expired)
        {
            return "4.4.7";
        }

        return (response ?? "").Split(' ', 3).Take(2).FirstOrDefault(IsEnhanced) ?? "5.0.0";
    }

    private static bool IsEnhanced(string word)
    {
        var parts = word.Split('.');
        return parts.Length == 3 && parts[0] is "4" or "5" && parts.Skip(1).All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit));
    }
}
