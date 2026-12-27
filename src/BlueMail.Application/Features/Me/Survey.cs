using BlueMail.Application.Common;
using BlueMail.Application.Features.Admin.Policies;
using BlueMail.Domain.Admin;
using BlueMail.Infrastructure.Persistence;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Me;

/// <summary>
/// "Would you recommend BlueMail?" (BlueAdmin contract 10.5, P-MAIL-28; Microsoft 365 asks its people the same). Asked at most once in 90
/// days, not in someone's first 14 days, and only where the organisation lets it.
/// </summary>
public static class Survey
{
    public static readonly TimeSpan Every = TimeSpan.FromDays(90);
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromDays(1);
    public const int NewcomerDays = 14;
}

/// <param name="Ask">Show the question now. Said once: whoever closes it, or only leaves the page, is not asked again for 90 days.</param>
public sealed record SurveyAskDto(bool Ask);

public sealed record AskSurveyCommand : IRequest<SurveyAskDto>;

public sealed class AskSurveyHandler(BlueMailDbContext db, ICurrentUser me, PolicyService policies) : IRequestHandler<AskSurveyCommand, SurveyAskDto>
{
    public async Task<SurveyAskDto> Handle(AskSurveyCommand request, CancellationToken ct)
    {
        if (!await policies.BoolAsync(me.TenantId, await policies.OrgUnitOfAsync(me.UserId, ct), PolicyKeys.NpsSurvey, ct))
        {
            return new SurveyAskDto(false);
        }

        var now = DateTimeOffset.UtcNow;
        var known = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-Survey.NewcomerDays);
        if (!await db.UserActivityDays.AsNoTracking().AnyAsync(a => a.UserId == me.UserId && a.Day <= known, ct))
        {
            return new SurveyAskDto(false);
        }

        // One statement: two tabs that ask at the same moment get one yes.
        var before = now - Survey.Every;
        var claimed = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO mail.survey_prompts AS p (user_id, tenant_id, asked_at, answered) VALUES ({me.UserId}, {me.TenantId}, {now}, false)
            ON CONFLICT (user_id) DO UPDATE SET asked_at = excluded.asked_at, answered = false WHERE p.asked_at < {before}
            """, ct);
        return new SurveyAskDto(claimed == 1);
    }
}

public sealed record AnswerSurveyCommand(int Score) : IRequest<Unit>;

public sealed class AnswerSurveyValidator : AbstractValidator<AnswerSurveyCommand>
{
    public AnswerSurveyValidator() => RuleFor(x => x.Score).InclusiveBetween(0, 10);
}

/// <summary>Counts only as the answer to a question just asked, once: nobody votes twice.</summary>
public sealed class AnswerSurveyHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<AnswerSurveyCommand, Unit>
{
    public async Task<Unit> Handle(AnswerSurveyCommand c, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var asked = now - Survey.AnswerWithin;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.SurveyPrompts.Where(p => p.UserId == me.UserId && !p.Answered && p.AskedAt > asked).ExecuteUpdateAsync(p => p.SetProperty(x => x.Answered, true), ct) == 0)
        {
            throw AppException.Conflict("survey_not_asked");
        }

        db.SurveyAnswers.Add(new SurveyAnswer { Id = Guid.NewGuid(), TenantId = me.TenantId, Day = DateOnly.FromDateTime(now.UtcDateTime), Score = c.Score });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Unit.Value;
    }
}
