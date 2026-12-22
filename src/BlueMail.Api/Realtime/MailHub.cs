using System.Text.Json;
using System.Security.Claims;
using BlueID.AspNetCore;
using BlueMail.Api.Auth;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using BlueMail.MailStore;
using Microsoft.AspNetCore.SignalR;
using StackExchange.Redis;

namespace BlueMail.Api.Realtime;

/// <summary>
/// Real-time mailbox changes (PROMPT 6.2). A client subscribes to the mailboxes it may read; the hub checks
/// access with IMailStore.OpenAsync. Payloads carry only mailbox id, modseq and kind - the client then calls
/// GET /mail/changes, so nothing private travels through the hub and a missed event is never a missed change.
/// </summary>
public sealed class MailHub(IMailStore store, IServiceProvider services, MailHubConnections connections) : Hub
{
    public static string Group(Guid mailboxId) => "mbx:" + mailboxId.ToString("N");

    /// <summary>
    /// Connections one person may hold to this API instance (tabs and devices). The rate limit counts requests, not
    /// connections that stay: one address held thousands of them in the API's memory (BUG-315).
    /// </summary>
    public const int MaxConnectionsPerUser = 20;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> PerUser = new();
    private const string CountedKey = "bm.counted-user";

    /// <summary>Connections of one person now (tests).</summary>
    public static int ConnectionsOf(Guid userId) => PerUser.GetValueOrDefault(userId);

    /// <summary>
    /// Subscriptions one person may ask for in a minute, over all their connections. Hub calls travel inside the WebSocket,
    /// past the API's per-minute request limit, and each one checks the token and reads the database: a client calling
    /// Subscribe in a loop sent thousands of queries a second (BUG-323). A page subscribes when it opens or changes mailbox.
    /// </summary>
    public const int MaxSubscribesPerMinute = 60;

    private sealed class Window
    {
        public long Minute;
        public int Count;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Window> Subscribes = new();

    private static bool TakeSubscribe(Guid userId)
    {
        var w = Subscribes.GetOrAdd(userId, _ => new Window());
        var minute = Environment.TickCount64 / 60_000;
        lock (w)
        {
            if (w.Minute != minute)
            {
                (w.Minute, w.Count) = (minute, 0);
            }

            return ++w.Count <= MaxSubscribesPerMinute;
        }
    }

    public override async Task OnConnectedAsync()
    {
        if (Context.User is not { } p || BlueIdApiAuthentication.Caller(p) is not { } caller)
        {
            Context.Abort();
            return;
        }

        var userId = BlueIdKeys.Of(caller.Person.Sub);
        if (PerUser.AddOrUpdate(userId, 1, (_, n) => n + 1) > MaxConnectionsPerUser)
        {
            Release(userId);
            Context.Abort();
            return;
        }

        Context.Items[CountedKey] = userId;
        connections.Opened(Context, BlueIdKeys.Of(caller.Person.Tid), userId);
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Closed(Context.ConnectionId);
        if (Context.Items.TryGetValue(CountedKey, out var counted) && counted is Guid userId)
        {
            Context.Items.Remove(CountedKey);
            Release(userId);
        }

        return base.OnDisconnectedAsync(exception);
    }

    private static void Release(Guid userId)
    {
        if (PerUser.AddOrUpdate(userId, 0, (_, n) => n - 1) <= 0)
        {
            PerUser.TryRemove(new KeyValuePair<Guid, int>(userId, 0));
            Subscribes.TryRemove(userId, out _); // a reconnect within the minute starts a new count: bounded by the connection limit
        }
    }

    /// <summary>
    /// Hub calls run outside the HTTP request pipeline (no ICurrentUser), and a connection lives for hours: the
    /// session behind the token is validated again on every subscription, so a revoked session cannot subscribe.
    /// </summary>
    public async Task<Guid> Subscribe(Guid? mailboxId)
    {
        if (Context.Items.TryGetValue(CountedKey, out var counted) && counted is Guid person && !TakeSubscribe(person))
        {
            throw new HubException("rate_limited");
        }

        var (tenantId, userId) = await BlueIdCallerAsync();
        try
        {
            var access = await store.OpenAsync(tenantId, userId, mailboxId, Context.ConnectionAborted);
            access.Require(MailboxRights.Read); // a send-only member follows nothing of the mailbox (BUG-399)
            await Groups.AddToGroupAsync(Context.ConnectionId, Group(access.MailboxId), Context.ConnectionAborted);
            connections.Subscribed(Context.ConnectionId, access.MailboxId);
            return access.MailboxId;
        }
        catch (MailboxAccessDeniedException)
        {
            throw new HubException("mailbox_not_found");
        }
    }

    /// <summary>BlueID (docs/13 3.3): the token is checked again against the revocations BlueID sent; a locked mailbox cannot subscribe.</summary>
    private async Task<(Guid TenantId, Guid UserId)> BlueIdCallerAsync()
    {
        var p = Context.User;
        if (p is null || BlueIdApiAuthentication.Caller(p) is not { } caller
            || await services.GetRequiredService<IBlueIdRevocations>().CheckAsync(p, Context.ConnectionAborted) is not null)
        {
            Context.Abort();
            throw new HubException("unauthenticated");
        }

        var userId = BlueIdKeys.Of(caller.Person.Sub);
        var tenantId = BlueIdKeys.Of(caller.Person.Tid);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        if (await db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.TenantId == tenantId && m.OwnerId == userId
                && m.OwnerKind == BlueMail.Domain.Mail.MailboxOwnerKind.User && m.LockedAt != null && m.DeletedAt == null, Context.ConnectionAborted))
        {
            throw new HubException("mailbox_locked");
        }

        return (tenantId, userId);
    }

    public Task Unsubscribe(Guid mailboxId)
    {
        connections.Unsubscribed(Context.ConnectionId, mailboxId);
        return Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(mailboxId));
    }
}

/// <summary>
/// Forwards Valkey mailbox events (published by every process that writes mail, e.g. BlueMail.Mx) to the hub
/// groups of this API instance. Every instance subscribes, so this is the cross-process backplane.
/// </summary>
public sealed class MailEventRelay(IConnectionMultiplexer valkey, IHubContext<MailHub> hub, ILogger<MailEventRelay> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var sub = valkey.GetSubscriber();
        var queue = await sub.SubscribeAsync(RedisChannel.Pattern(ValkeyMailEvents.ChannelPrefix + "*"));
        stoppingToken.Register(() => queue.Unsubscribe());
        while (!stoppingToken.IsCancellationRequested)
        {
            ChannelMessage msg;
            try
            {
                msg = await queue.ReadAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or System.Threading.Channels.ChannelClosedException)
            {
                break;
            }

            try
            {
                using var doc = JsonDocument.Parse((string)msg.Message!);
                var mailbox = doc.RootElement.GetProperty("mailboxId").GetGuid();
                var modseq = doc.RootElement.GetProperty("modseq").GetInt64();
                var kind = doc.RootElement.GetProperty("kind").GetString();
                await hub.Clients.Group(MailHub.Group(mailbox)).SendAsync("mailboxChanged", new { mailboxId = mailbox, modseq, kind }, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // One event that cannot be passed on must not stop the relay, and with it the API.
                log.LogWarning(ex, "Ignoring malformed mailbox event on {Channel}", (string?)msg.Channel);
            }
        }
    }
}
