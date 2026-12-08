using System.Net;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Admin.Policies;
using BlueMail.Domain.Admin;
using BlueMail.Infrastructure.Persistence;
using FluentValidation;
using MediatR;
using StackExchange.Redis;

namespace BlueMail.Application.Features.Me;

/// <summary>The parts of BlueMail a piece of feedback can be about (P-MAIL-17); BlueAdmin shows each by its label.</summary>
public static class FeedbackAreas
{
    public static readonly IReadOnlyList<string> All = ["mail", "compose", "calendar", "contacts", "tasks", "search", "attachments", "settings", "other"];

    public static readonly IReadOnlyList<string> Kinds = ["PRAISE", "PROBLEM", "SUGGESTION"];

    public static readonly IReadOnlyList<string> Platforms = ["web", "desktop", "android", "ios"];

    public const int MaxText = 4000;

    /// <summary>At most this many a person sends in an hour; more is refused (a stuck button or a script, not a person).</summary>
    public const int MaxPerHour = 10;

    public static async Task<bool> AllowedAsync(PolicyService policies, Guid tenant, Guid user, CancellationToken ct) =>
        await policies.BoolAsync(tenant, await policies.OrgUnitOfAsync(user, ct), PolicyKeys.UserFeedback, ct);
}

/// <summary>
/// Feedback a person sends from the web app to their organisation's administrators (P-MAIL-17, BlueAdmin contract 11.1, docs/00 D47), as
/// Outlook's Help › Feedback, read by the admin center's Health › Product feedback. Microsoft Learn "Manage feedback policies"
/// (feedback-overview): the admin center shows who sent it only if the user agreed to be contacted. BlueMail keeps the sender only then.
/// </summary>
public sealed record SendFeedbackCommand(string Kind, int? Rating, string Text, string Area, string Platform, string? AppVersion, bool ContactAllowed)
    : IRequest<SendFeedbackResult>;

public sealed record SendFeedbackResult(Guid Id);

public sealed class SendFeedbackValidator : AbstractValidator<SendFeedbackCommand>
{
    public SendFeedbackValidator()
    {
        RuleFor(r => r.Kind).Must(k => FeedbackAreas.Kinds.Contains(k)).WithErrorCode("invalid_option");
        RuleFor(r => r.Rating).InclusiveBetween(1, 5);
        RuleFor(r => r.Text).NotEmpty().Must(t => t is not null && t.Trim().Length > 0).MaximumLength(FeedbackAreas.MaxText);
        RuleFor(r => r.Area).Must(a => FeedbackAreas.All.Contains(a)).WithErrorCode("invalid_option");
        RuleFor(r => r.Platform).Must(p => FeedbackAreas.Platforms.Contains(p)).WithErrorCode("invalid_option");
        RuleFor(r => r.AppVersion).MaximumLength(40);
    }
}

public sealed class SendFeedbackHandler(BlueMailDbContext db, ICurrentUser me, PolicyService policies, IConnectionMultiplexer valkey)
    : IRequestHandler<SendFeedbackCommand, SendFeedbackResult>
{
    public async Task<SendFeedbackResult> Handle(SendFeedbackCommand request, CancellationToken ct)
    {
        if (!await FeedbackAreas.AllowedAsync(policies, me.TenantId, me.UserId, ct))
        {
            throw AppException.Forbidden("feedback_disabled");
        }

        // Counted in Valkey per person and hour: a row without consent does not say who sent it.
        var now = DateTimeOffset.UtcNow;
        var key = $"bm:feedback:{me.TenantId:N}:{me.UserId:N}:{now:yyyyMMddHH}";
        var store = valkey.GetDatabase();
        var count = await store.StringIncrementAsync(key);
        if (count == 1)
        {
            await store.KeyExpireAsync(key, TimeSpan.FromHours(2));
        }

        if (count > FeedbackAreas.MaxPerHour)
        {
            throw new AppException("rate_limited", HttpStatusCode.TooManyRequests);
        }

        var row = new ProductFeedback
        {
            Id = Guid.CreateVersion7(),
            TenantId = me.TenantId,
            Kind = request.Kind,
            Rating = request.Rating,
            Text = request.Text.Trim(),
            Area = request.Area,
            Platform = request.Platform,
            AppVersion = string.IsNullOrWhiteSpace(request.AppVersion) ? null : request.AppVersion.Trim(),
            ContactAllowed = request.ContactAllowed,
            UserId = request.ContactAllowed ? me.UserId : null,
            CreatedAt = now,
        };
        db.ProductFeedback.Add(row);
        await db.SaveChangesAsync(ct);
        return new SendFeedbackResult(row.Id);
    }
}
