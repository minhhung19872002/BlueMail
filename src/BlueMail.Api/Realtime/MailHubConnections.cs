using System.Collections.Concurrent;
using System.Security.Claims;
using BlueID.AspNetCore;
using BlueMail.Api.Auth;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace BlueMail.Api.Realtime;

/// <summary>
/// The hub connections open on this API instance and the mailboxes each one follows. Access was checked only when a connection
/// subscribed: a member removed from a shared mailbox, a revoked session or a locked account kept the stream of that mailbox's
/// changes for as long as the WebSocket stayed open (BUG-399). Every connection is checked again every few minutes and at once
/// when its person is invalidated (the channel IMAP listens to): it is closed, or leaves the mailboxes it may no longer read.
/// </summary>
public sealed class MailHubConnections(IServiceProvider services, IHubContext<MailHub> hub, ILogger<MailHubConnections> log)
{
    private sealed class Entry(HubCallerContext context, Guid tenantId, Guid userId)
    {
        public HubCallerContext Context { get; } = context;
        public Guid TenantId { get; } = tenantId;
        public Guid UserId { get; } = userId;
        public ConcurrentDictionary<Guid, byte> Mailboxes { get; } = new();
    }

    private readonly ConcurrentDictionary<string, Entry> _open = new();

    public void Opened(HubCallerContext context, Guid tenantId, Guid userId) => _open[context.ConnectionId] = new Entry(context, tenantId, userId);

    public void Closed(string connectionId) => _open.TryRemove(connectionId, out _);

    public void Subscribed(string connectionId, Guid mailboxId)
    {
        if (_open.TryGetValue(connectionId, out var e))
        {
            e.Mailboxes[mailboxId] = 0;
        }
    }

    public void Unsubscribed(string connectionId, Guid mailboxId)
    {
        if (_open.TryGetValue(connectionId, out var e))
        {
            e.Mailboxes.TryRemove(mailboxId, out _);
        }
    }

    public Task RecheckUserAsync(Guid userId) => RecheckAsync(_open.Values.Where(e => e.UserId == userId).ToList());

    public Task RecheckAllAsync() => RecheckAsync(_open.Values.ToList());

    private async Task RecheckAsync(List<Entry> entries)
    {
        foreach (var e in entries)
        {
            try
            {
                await RecheckAsync(e);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Checking the hub connection {Connection} again failed", e.Context.ConnectionId);
            }
        }
    }

    private async Task RecheckAsync(Entry e)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var user = e.Context.User;
        if (user is null || BlueIdApiAuthentication.Caller(user) is null
            || await scope.ServiceProvider.GetRequiredService<IBlueIdRevocations>().CheckAsync(user, CancellationToken.None) is not null
            || await db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.TenantId == e.TenantId && m.OwnerId == e.UserId
                && m.OwnerKind == BlueMail.Domain.Mail.MailboxOwnerKind.User && m.LockedAt != null && m.DeletedAt == null))
        {
            Closed(e.Context.ConnectionId);
            e.Context.Abort();
            return;
        }

        var store = scope.ServiceProvider.GetRequiredService<IMailStore>();
        foreach (var mailbox in e.Mailboxes.Keys.ToList())
        {
            try
            {
                (await store.OpenAsync(e.TenantId, e.UserId, mailbox, CancellationToken.None)).Require(MailboxRights.Read);
            }
            catch (MailboxAccessDeniedException)
            {
                e.Mailboxes.TryRemove(mailbox, out _);
                await hub.Groups.RemoveFromGroupAsync(e.Context.ConnectionId, MailHub.Group(mailbox));
            }
        }
    }
}

/// <summary>Runs <see cref="MailHubConnections"/> checks: on every invalidation of a person, and every <see cref="Interval"/>.</summary>
public sealed class MailHubRecheckService(MailHubConnections connections, IConnectionMultiplexer valkey, ILogger<MailHubRecheckService> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var sub = valkey.GetSubscriber();
        var channel = RedisChannel.Literal(SessionValidator.Channel);
        Action<RedisChannel, RedisValue> handler = (from, value) =>
        {
            if (Guid.TryParse(value.ToString(), out var id))
            {
                _ = connections.RecheckUserAsync(id);
            }
        };
        await sub.SubscribeAsync(channel, handler);
        try
        {
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await connections.RecheckAllAsync();
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.LogWarning(e, "Checking open hub connections again failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await sub.UnsubscribeAsync(channel, handler); // only this handler: others listen on the channel too
        }
    }
}
