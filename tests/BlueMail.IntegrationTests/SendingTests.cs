using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.Sending;
using BlueMail.Dns;
using BlueMail.Domain.Admin;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Outbound;
using BlueMail.Protocols.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlueMail.IntegrationTests;

/// <summary>A receiving MTA for tests: per-recipient answers are programmable; counts fully acknowledged messages.</summary>
internal sealed class FakeMx : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    public ConcurrentDictionary<string, Func<SmtpReply?>> Rcpt { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentBag<(string[] Rcpts, byte[] Data)> Received { get; } = [];
    public ConcurrentBag<string> MailFrom { get; } = [];

    /// <summary>When set, the final reply to DATA/BDAT waits for it (to simulate a worker killed mid-transaction).</summary>
    public TaskCompletionSource? HoldFinalReply { get; set; }

    /// <summary>Set once the content of a message has arrived.</summary>
    public TaskCompletionSource ContentArrived { get; } = new();

    /// <summary>The words of the reply to an accepted message.</summary>
    public string FinalText { get; set; } = "queued as fake";

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public FakeMx()
    {
        _listener.Start();
        _ = AcceptLoop();
    }

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient c;
            try
            {
                c = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                using (c)
                {
                    var session = new SmtpServerSession(new SmtpServerOptions { Hostname = "mx.partner.test" }, new Handler(this),
                        new SmtpEnvelope { RemoteAddress = IPAddress.Loopback });
                    await new SmtpTransport(c.GetStream(), session, new SmtpTransportOptions(), NullLogger.Instance).RunAsync(_stop.Token);
                }
            });
        }
    }

    private sealed class Handler(FakeMx mx) : ISmtpHandler
    {
        public ValueTask<SmtpReply?> OnConnectAsync(SmtpEnvelope s, CancellationToken ct) => ValueTask.FromResult<SmtpReply?>(null);
        public ValueTask<SmtpReply?> OnMailFromAsync(SmtpEnvelope s, SmtpPath f, CancellationToken ct)
        {
            mx.MailFrom.Add(f.IsNull ? "" : f.Address);
            return ValueTask.FromResult<SmtpReply?>(null);
        }

        public ValueTask<SmtpReply?> OnRecipientAsync(SmtpEnvelope s, SmtpPath r, CancellationToken ct) =>
            ValueTask.FromResult(mx.Rcpt.TryGetValue(r.Address, out var f) ? f() : null);

        public async ValueTask<SmtpReply> OnMessageAsync(SmtpEnvelope s, Stream m, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            await m.CopyToAsync(ms, ct);
            mx.ContentArrived.TrySetResult();
            if (mx.HoldFinalReply is { } hold)
            {
                await hold.Task.WaitAsync(ct);
            }

            mx.Received.Add((s.Recipients.Select(r => r.Address).ToArray(), ms.ToArray()));
            return new SmtpReply(250, "2.0.0", mx.FinalText);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        _stop.Dispose();
    }
}

[Collection(StackCollection.Name)]
public class SendingTests(StackFixture stack)
{
    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private static async Task<Guid> SaveDraft(HttpClient api, object state)
    {
        var d = await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state }));
        return d.GetProperty("id").GetGuid();
    }

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> f)
    {
        await using var scope = stack.ApiScope();
        return await f(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    [Fact]
    public async Task A_mail_program_cannot_name_someone_else_as_sender_or_add_a_second_from()
    {
        // BUG-179: only the first From was checked; Sender (Outlook shows "Sender on behalf of From") was not checked at all.
        var lan = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var login = new BlueMail.Application.Features.MailAccess.MailLogin(lan.Id, lan.TenantId, lan.PrimaryEmail, "", null, null);
        Task<SubmissionReply> Send(string headers) => submit.SubmitAsync(login, ["quang@bluemail.test"], new MemoryStream(Encoding.ASCII.GetBytes(
            headers + $"To: quang@bluemail.test\r\nSubject: sender\r\nMessage-ID: <{Guid.NewGuid():N}@bluemail.test>\r\n\r\nx\r\n")), CancellationToken.None);

        var asBoss = await Send("From: lan@bluemail.test\r\nSender: hoa@bluemail.test\r\n");
        asBoss.Code.Should().Be(550, asBoss.Text);
        (await Send("From: lan@bluemail.test\r\nFrom: hoa@bluemail.test\r\n")).Code.Should().Be(550);
        (await Send("From: lan@bluemail.test\r\nSender: lan@bluemail.test\r\nSender: hoa@bluemail.test\r\n")).Code.Should().Be(550);
        (await Send("From: lan@bluemail.test\r\nSender: Lan <lan@bluemail.test>\r\n")).Code.Should().Be(250, "naming oneself is fine");
    }

    [Fact]
    public async Task A_message_submitted_in_parts_reaches_the_outside_recipients_of_every_part_once()
    {
        // BUG-502: the second part (same Message-ID, other recipients) was answered 250 and its outside recipients were left out.
        var lan = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var login = new BlueMail.Application.Features.MailAccess.MailLogin(lan.Id, lan.TenantId, lan.PrimaryEmail, "", null, null);
        var tag = Guid.NewGuid().ToString("N");
        var raw = Encoding.ASCII.GetBytes($"From: lan@bluemail.test\r\nTo: a@partner.test\r\nSubject: parts\r\nMessage-ID: <{tag}@bluemail.test>\r\n\r\nx\r\n");
        foreach (var part in new[] { new[] { "a@partner.test", "b@partner.test" }, ["B@partner.test", "c@other.test"], ["c@other.test"] })
        {
            (await submit.SubmitAsync(login, part, new MemoryStream(raw), CancellationToken.None)).Code.Should().Be(250);
        }

        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().Where(m => m.RfcMessageId == tag + "@bluemail.test")
            .Join(db.OutboundRecipients.IgnoreQueryFilters(), m => m.Id, r => r.OutboundMessageId, (_, r) => r.Rcpt).ToListAsync());
        queued.Should().BeEquivalentTo("a@partner.test", "b@partner.test", "c@other.test");
    }

    [Fact]
    public async Task A_mailbox_that_fails_does_not_stop_a_submission_and_a_refused_one_leaves_no_sent_copy()
    {
        var lan = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
        var stuck = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == "mei@bluemail.test")).Select(m => m.Id).SingleAsync());
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var login = new BlueMail.Application.Features.MailAccess.MailLogin(lan.Id, lan.TenantId, lan.PrimaryEmail, "", null, null);
        async Task<string> Send(int code, string subject, params string[] to)
        {
            var id = Guid.NewGuid().ToString("N") + "@bluemail.test";
            var reply = await submit.SubmitAsync(login, to, new MemoryStream(Encoding.ASCII.GetBytes(
                $"From: lan@bluemail.test\r\nTo: {string.Join(", ", to)}\r\nSubject: {subject}\r\nMessage-ID: <{id}>\r\n\r\nx\r\n")), CancellationToken.None);
            reply.Code.Should().Be(code, reply.Text);
            return id;
        }

        // BUG-508: those after such a mailbox, the outside ones included, got nothing as long as it failed.
        string rfc;
        await using (await stack.RefuseWritesAsync(stuck))
        {
            rfc = await Send(250, "stuck", "mei@bluemail.test", "hoa@bluemail.test", "after@partner.test");
            var alone = () => Send(250, "alone", "mei@bluemail.test");
            await alone.Should().ThrowAsync<InvalidOperationException>("nobody has it: the program tries again");
        }

        (await CountMessages("mei@bluemail.test", rfc, "INBOX"), await CountMessages("hoa@bluemail.test", rfc, "INBOX")).Should().Be((0, 1));
        (await Db(db => db.OutboundMessages.IgnoreQueryFilters().CountAsync(m => m.RfcMessageId == rfc))).Should().Be(1);
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "Delivery Status Notification (Failure)" && m.InReplyTo == rfc))).Should().Be(1);

        // BUG-509: refused by the organisation's rule, yet a copy in Sent said it went out.
        using var admin = await Client("lan@bluemail.test");
        var word = "refuse-" + Guid.NewGuid().ToString("N")[..8];
        var rule = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/routing-rules", new
        {
            name = word, direction = "OUTBOUND", condition = new { subjectContains = word }, action = new { type = "REJECT" }, isEnabled = true,
        }))).GetGuid();
        try
        {
            var refused = await Send(550, word, "hoa@bluemail.test");
            (await CountMessages("lan@bluemail.test", refused, "SENT")).Should().Be(0);
        }
        finally
        {
            (await admin.DeleteAsync($"/api/v1/admin/routing-rules/{rule}")).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task A_mailbox_that_cannot_take_the_message_keeps_nobody_else_from_theirs()
    {
        // BUG-503: the recipients after it, outside ones too, waited for it as long as it failed, and in the end got nothing.
        using var tomas = await Client("tomas@acme.test");
        var stuck = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == "amara@acme.test")).Select(m => m.Id).SingleAsync());
        async Task<Outgoing> Round(Guid id, bool fails)
        {
            await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).ExecuteUpdateAsync(o => o.SetProperty(x => x.ClaimedAt, DateTimeOffset.UtcNow.AddHours(-1))));
            var round = () => Dispatcher.RunOnceAsync(default);
            if (fails)
            {
                await round.Should().ThrowAsync<Exception>();
            }
            else
            {
                await round();
            }

            return await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == id));
        }

        async Task<(Guid Id, string Rfc)> Queue()
        {
            var outside = $"out-{Guid.NewGuid().ToString("N")[..8]}@partner.test";
            var draft = await SaveDraft(tomas, new
            {
                from = "tomas@acme.test", subject = "stuck", html = "<p>x</p>", attachments = Array.Empty<object>(),
                to = new[] { new { address = "amara@acme.test" }, new { address = "olivia@acme.test" }, new { address = outside } },
            });
            var s = await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/drafts/{draft}/send", new { scheduleAt = DateTimeOffset.UtcNow.AddHours(1) }));
            var id = s.GetProperty("outgoingId").GetGuid();
            await MakeDue(id);
            return (id, (await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).Select(o => o.RfcMessageId).SingleAsync())).Trim('<', '>'));
        }

        Task<int> Outside(Guid id) => Db(db => db.OutboundMessages.IgnoreQueryFilters().CountAsync(m => m.OutgoingId == id));

        // The mailbox comes back: it gets its copy, nobody else a second one.
        var (first, rfc) = await Queue();
        await using (await stack.RefuseWritesAsync(stuck))
        {
            (await Round(first, fails: true)).Status.Should().Be(OutgoingStatus.Submitting);
            (await CountMessages("olivia@acme.test", rfc, "INBOX"), await Outside(first)).Should().Be((1, 1));
        }

        (await Round(first, fails: false)).Status.Should().Be(OutgoingStatus.Submitted);
        (await CountMessages("amara@acme.test", rfc, "INBOX"), await CountMessages("olivia@acme.test", rfc, "INBOX"), await Outside(first)).Should().Be((1, 1, 1));
        (await Db(db => db.MailLog.IgnoreQueryFilters().CountAsync(l => l.RfcMessageId == rfc && l.Rcpt == "olivia@acme.test"))).Should().Be(1, "delivered once: the trace said so again at every try");

        // It does not: after an hour the send is done and its sender hears about that one recipient.
        var (second, rfc2) = await Queue();
        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == second).ExecuteUpdateAsync(o => o.SetProperty(x => x.Attempts, OutgoingDispatcher.MaxMailboxAttempts - 1)));
        await using (await stack.RefuseWritesAsync(stuck))
        {
            (await Round(second, fails: false)).Status.Should().Be(OutgoingStatus.Submitted);
        }

        (await CountMessages("amara@acme.test", rfc2, "INBOX"), await CountMessages("olivia@acme.test", rfc2, "INBOX"), await Outside(second)).Should().Be((0, 1, 1));
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "Delivery Status Notification (Failure)" && m.InReplyTo == rfc2))).Should().Be(1);
    }

    /// <summary>Leaves the person's mailbox only <paramref name="bytes"/> of room; returns the quota it had.</summary>
    private async Task<(Guid Mailbox, long Quota)> LeaveRoomAsync(string email, long bytes)
    {
        var box = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null
            && db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == email)).Select(m => new { m.Id, m.QuotaBytes }).SingleAsync());
        var used = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == box.Id && m.ExpungedAt == null && m.DeletedAt == null).SumAsync(m => m.Size));
        await SetQuotaAsync(box.Id, used + bytes);
        return (box.Id, box.QuotaBytes);
    }

    private Task<int> SetQuotaAsync(Guid mailbox, long bytes) =>
        Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox).ExecuteUpdateAsync(s => s.SetProperty(m => m.QuotaBytes, bytes)));

    /// <summary>Queues a send of the web and tries it once while one mailbox refuses it; the caller tries it again.</summary>
    private async Task<(Guid Id, string Rfc)> SendWhileStuckAsync(HttpClient api, string stuck, string subject, params string[] to)
    {
        var draft = await SaveDraft(api, new { subject, html = "<p>x</p>", to = to.Select(address => new { name = (string?)null, address }).ToArray() });
        var id = (await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draft}/send", new { undoSeconds = 0 }))).GetProperty("outgoingId").GetGuid();
        await MakeDue(id);
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == stuck)).Select(m => m.Id).SingleAsync());
        await using (await stack.RefuseWritesAsync(mailbox))
        {
            var round = () => Dispatcher.RunOnceAsync(default);
            await round.Should().ThrowAsync<Exception>();
        }

        var rfc = (await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).Select(o => o.RfcMessageId).SingleAsync())).Trim('<', '>');
        return (id, rfc);
    }

    /// <summary>The lease of a failed try is over: the dispatcher takes the send again.</summary>
    private async Task TryAgainAsync(Guid id)
    {
        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).ExecuteUpdateAsync(o => o.SetProperty(x => x.ClaimedAt, DateTimeOffset.UtcNow.AddHours(-1))));
        await Dispatcher.RunOnceAsync(default);
        (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == id))).Status.Should().Be(OutgoingStatus.Submitted);
    }

    private Task<int> FailureNotices(string rfc) =>
        Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "Delivery Status Notification (Failure)" && m.InReplyTo == rfc));

    [Fact]
    public async Task Someone_who_has_the_message_is_not_reported_as_full_when_the_send_is_tried_again()
    {
        // The first try gave Olivia her copy, which left no room for a second: the next try told the sender "552 Mailbox full" about her.
        using var tomas = await Client("tomas@acme.test");
        var (id, rfc) = await SendWhileStuckAsync(tomas, "amara@acme.test", "full after", "amara@acme.test", "olivia@acme.test");
        (await CountMessages("olivia@acme.test", rfc, "INBOX")).Should().Be(1);
        var (mailbox, quota) = await LeaveRoomAsync("olivia@acme.test", 10);
        try
        {
            await TryAgainAsync(id);
        }
        finally
        {
            await SetQuotaAsync(mailbox, quota);
        }

        (await CountMessages("olivia@acme.test", rfc, "INBOX"), await CountMessages("amara@acme.test", rfc, "INBOX"), await FailureNotices(rfc)).Should().Be((1, 1, 0));
    }

    [Fact]
    public async Task A_post_held_for_a_moderator_is_held_once_however_often_the_send_is_tried()
    {
        // Another recipient's mailbox failed: every try put one more copy before the moderator.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        using var ngoc = await Client("ngoc@bluemail.test");
        var address = $"moderated-{tag}@bluemail.test";
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", new
        {
            email = address, name = "Moderated", description = (string?)null, whoCanPost = "ANYONE", allowExternal = false, moderated = true,
        }))).GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = "tuan@bluemail.test", role = "MEMBER" })).EnsureSuccessStatusCode();

        var (id, rfc) = await SendWhileStuckAsync(ngoc, "mei@bluemail.test", "Held " + tag, address, "mei@bluemail.test");
        await TryAgainAsync(id);

        (await CountMessages("mei@bluemail.test", rfc, "INBOX")).Should().Be(1);
        (await Db(db => db.Quarantine.IgnoreQueryFilters().CountAsync(q => q.Subject == "Held " + tag))).Should().Be(1);
    }

    [Fact]
    public async Task A_post_held_for_a_moderator_is_held_once_when_only_its_log_row_failed()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        using var ngoc = await Client("ngoc@bluemail.test");
        var address = $"moderated-{tag}@bluemail.test";
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", new
        {
            email = address, name = "Moderated", description = (string?)null, whoCanPost = "ANYONE", allowExternal = false, moderated = true,
        }))).GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = "tuan@bluemail.test", role = "MEMBER" })).EnsureSuccessStatusCode();
        var draft = await SaveDraft(ngoc, new { subject = "Held " + tag, html = "<p>x</p>", to = new[] { new { address } } });
        var id = (await Data(await ngoc.PostAsJsonAsync($"/api/v1/mail/drafts/{draft}/send", new { undoSeconds = 0 }))).GetProperty("outgoingId").GetGuid();
        await MakeDue(id);
        await stack.SqlAsync($$"""
            CREATE FUNCTION mail.log_{{tag}}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$;
            CREATE TRIGGER log_{{tag}} BEFORE INSERT ON admin.mail_log FOR EACH ROW WHEN (NEW.rcpt = '{{address}}') EXECUTE FUNCTION mail.log_{{tag}}();
            """);
        try
        {
            await FluentActions.Awaiting(() => Dispatcher.RunOnceAsync(default)).Should().ThrowAsync<Exception>();
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER log_{tag} ON admin.mail_log; DROP FUNCTION mail.log_{tag}();");
        }

        await TryAgainAsync(id);
        (await Db(db => db.Quarantine.IgnoreQueryFilters().CountAsync(q => q.Subject == "Held " + tag))).Should().Be(1);
        (await Db(db => db.MailLog.IgnoreQueryFilters().CountAsync(l => l.Rcpt == address && l.Status == MailLogStatus.Quarantined))).Should().Be(1);
    }

    [Fact]
    public async Task A_mail_program_hears_when_the_message_does_not_fit_in_a_colleagues_mailbox()
    {
        // RCPT is asked before the size is known: the message was answered 250 and that recipient left out without a word.
        var lan = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var login = new BlueMail.Application.Features.MailAccess.MailLogin(lan.Id, lan.TenantId, lan.PrimaryEmail, "", null, null);
        var rfc = Guid.NewGuid().ToString("N") + "@bluemail.test";
        async Task Send() => (await submit.SubmitAsync(login, ["mei@bluemail.test", "hoa@bluemail.test"], new MemoryStream(Encoding.ASCII.GetBytes(
            $"From: lan@bluemail.test\r\nTo: mei@bluemail.test, hoa@bluemail.test\r\nSubject: big\r\nMessage-ID: <{rfc}>\r\n\r\n{string.Concat(Enumerable.Repeat("0123456789\r\n", 500))}")), CancellationToken.None))
            .Code.Should().Be(250);

        var (mailbox, quota) = await LeaveRoomAsync("mei@bluemail.test", 1000);
        try
        {
            await Send();
            (await CountMessages("mei@bluemail.test", rfc, "INBOX"), await CountMessages("hoa@bluemail.test", rfc, "INBOX"), await FailureNotices(rfc)).Should().Be((0, 1, 1));
            (await Db(db => db.MailLog.IgnoreQueryFilters().Where(l => l.RfcMessageId == rfc && l.Rcpt == "mei@bluemail.test").Select(l => l.SmtpResponse).SingleAsync()))
                .Should().Be("552 5.2.2 Mailbox full");
        }
        finally
        {
            await SetQuotaAsync(mailbox, quota);
        }

        // Submitted again: Mei gets it now; Hoa has it, so a mailbox without room for a second copy is no failure.
        (mailbox, quota) = await LeaveRoomAsync("hoa@bluemail.test", 1000);
        try
        {
            await Send();
        }
        finally
        {
            await SetQuotaAsync(mailbox, quota);
        }

        (await CountMessages("mei@bluemail.test", rfc, "INBOX"), await CountMessages("hoa@bluemail.test", rfc, "INBOX"), await FailureNotices(rfc)).Should().Be((1, 1, 1));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task An_outside_member_of_a_group_who_is_addressed_too_gets_one_copy_from_a_mail_program(bool groupFirst, bool otherSpelling)
    {
        // The group first: the member was queued twice, which the queue refuses, and the program tried again for ever.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        var (address, outside) = ($"nhom-{tag}@bluemail.test", $"bob-{tag}@partner.test");
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", new
        {
            email = address, name = "Outside", description = (string?)null, whoCanPost = "ANYONE", allowExternal = false, moderated = false,
        }))).GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = outside, role = "MEMBER" })).EnsureSuccessStatusCode();

        var lan = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var login = new BlueMail.Application.Features.MailAccess.MailLogin(lan.Id, lan.TenantId, lan.PrimaryEmail, "", null, null);
        var direct = otherSpelling ? outside.Replace("bob", "Bob", StringComparison.Ordinal) : outside;
        var reply = await submit.SubmitAsync(login, groupFirst ? [address, direct] : [direct, address], new MemoryStream(Encoding.ASCII.GetBytes(
            $"From: lan@bluemail.test\r\nTo: {address}, {direct}\r\nSubject: both\r\nMessage-ID: <{tag}@bluemail.test>\r\n\r\nx\r\n")), CancellationToken.None);
        reply.Code.Should().Be(250, reply.Text);

        var queued = await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Rcpt.ToLower() == outside).Select(r => r.Rcpt).ToListAsync());
        foreach (var rcpt in queued)
        {
            await LeaveNothingQueuedAsync(rcpt);
        }

        queued.Should().ContainSingle();
    }

    [Fact]
    public async Task A_message_first_saved_as_a_draft_by_the_mail_program_still_gets_its_sent_copy()
    {
        // The draft has the same Message-ID: it counted as the Sent copy, and once the program deleted it nothing was left.
        var lan = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == lan.Id && m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null).Select(m => m.Id).SingleAsync());
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var login = new BlueMail.Application.Features.MailAccess.MailLogin(lan.Id, lan.TenantId, lan.PrimaryEmail, "", null, null);
        var rfc = Guid.NewGuid().ToString("N") + "@bluemail.test";
        var raw = Encoding.ASCII.GetBytes($"From: lan@bluemail.test\r\nTo: hoa@bluemail.test\r\nSubject: from a draft\r\nMessage-ID: <{rfc}>\r\n\r\nx\r\n");
        await OutgoingDispatcher.DeliverRawAsync(scope.ServiceProvider.GetRequiredService<PgMailStore>(), lan.TenantId, raw, new MailboxDelivery(mailbox, [SystemLabels.Drafts]), default);

        for (var k = 0; k < 2; k++)
        {
            (await submit.SubmitAsync(login, ["hoa@bluemail.test"], new MemoryStream(raw), CancellationToken.None)).Code.Should().Be(250);
            (await CountMessages("lan@bluemail.test", rfc, SystemLabels.Sent)).Should().Be(1, "once, also when it is submitted again");
        }
    }

    [Fact]
    public async Task A_header_too_large_to_sign_is_refused_for_good()
    {
        // Signing it failed, and the mail program was told to try again later: it did, for ever.
        var lan = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var login = new BlueMail.Application.Features.MailAccess.MailLogin(lan.Id, lan.TenantId, lan.PrimaryEmail, "", null, null);
        var filler = string.Concat(Enumerable.Range(0, 600).Select(i => $"X-Filler-{i}: {new string('x', 900)}\r\n"));
        var reply = await submit.SubmitAsync(login, ["someone@outside.example"], new MemoryStream(Encoding.ASCII.GetBytes(
            $"From: lan@bluemail.test\r\nTo: someone@outside.example\r\nSubject: big\r\nMessage-ID: <{Guid.NewGuid():N}@bluemail.test>\r\n{filler}\r\nx\r\n")), CancellationToken.None);
        reply.Code.Should().Be(552, reply.Text);
    }

    [Fact]
    public async Task Without_write_access_a_draft_is_not_discarded_at_all()
    {
        // BUG-168: DiscardAsync marked the draft deleted first and only then hit the write check of the store, leaving its
        // message in Drafts with no draft behind it.
        using var api = await Client("lan@bluemail.test");
        var draftId = await SaveDraft(api, new { subject = "read only " + Guid.NewGuid().ToString("N")[..6], html = "<p>x</p>" });
        var draft = await Db(db => db.Drafts.IgnoreQueryFilters().SingleAsync(d => d.Id == draftId));
        await using var scope = stack.ApiScope();
        var readOnly = new MailboxAccess(draft.TenantId, draft.MailboxId, draft.UserId, MailboxRights.Read);
        var discard = () => scope.ServiceProvider.GetRequiredService<DraftService>().DiscardAsync(readOnly, draftId, default);
        await discard.Should().ThrowAsync<MailboxAccessDeniedException>();
        (await Db(db => db.Drafts.IgnoreQueryFilters().AnyAsync(d => d.Id == draftId && d.DeletedAt == null))).Should().BeTrue();
        (await api.DeleteAsync($"/api/v1/mail/drafts/{draftId}")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_large_json_body_waits_for_the_memory_budget_before_it_is_read()
    {
        // BUG-304: a JSON body is read and parsed whole before validation (87 MB more for 30 MB); a few at once of one signed-in
        // person ran the API out of memory. Large ones now wait for a share of their own budget.
        using var api = await Client("lan@bluemail.test");
        var budget = stack.Api.Services.GetRequiredService<BlueMail.Application.Web.JsonBodyBudget>();
        var held = await budget.ReserveAsync(long.MaxValue, default);
        Task<HttpResponseMessage> answer;
        try
        {
            answer = api.PostAsJsonAsync("/api/v1/mail/drafts", new { state = new { subject = "big " + Guid.NewGuid().ToString("N")[..6], html = "<p>" + new string('x', 2_000_000) + "</p>" } });
            await Task.Delay(1500);
            answer.IsCompleted.Should().BeFalse("the draft waits while the budget is held");
        }
        finally
        {
            held.Dispose();
        }

        var draftId = (await Data(await answer)).GetProperty("id").GetGuid();
        (await api.DeleteAsync($"/api/v1/mail/drafts/{draftId}")).EnsureSuccessStatusCode();
        budget.InUseMb.Should().Be(0);
    }

    [Fact]
    public async Task Uploads_started_at_once_stay_within_the_bytes_bound()
    {
        // BUG-307: each upload counted what the person held, then was added: uploads started at once all saw nothing held, and
        // every one of them took 2 GB of the 20 GB bound.
        var sub = Guid.NewGuid();
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "lan@bluemail.test").Select(u => u.TenantId).SingleAsync());
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), $"up-{sub.ToString("N")[..8]}@bluemail.test",
            licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        try
        {
            using var go = new SemaphoreSlim(0);
            var starts = Enumerable.Range(0, 16).Select(async i =>
            {
                await go.WaitAsync();
                using var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
                create.Headers.Add("Tus-Resumable", "1.0.0");
                create.Headers.Add("Upload-Length", UploadService.MaxFileBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
                create.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"big-{i}.bin")));
                return (await api.SendAsync(create)).StatusCode;
            }).ToList();
            go.Release(16);
            var codes = await Task.WhenAll(starts);
            codes.Should().OnlyContain(c => c == HttpStatusCode.Created || c == HttpStatusCode.BadRequest);
            ((await Db(db => db.Uploads.IgnoreQueryFilters().Where(u => u.UserId == sub).SumAsync(u => (long?)u.Length))) ?? 0)
                .Should().BeLessThanOrEqualTo(UploadService.MaxOpenBytes);
        }
        finally
        {
            await Db(db => db.Uploads.IgnoreQueryFilters().Where(u => u.UserId == sub).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task Uploads_kept_by_one_person_are_bounded_in_bytes()
    {
        // BUG-225: 200 uploads of 2 GB (31 days when shared as large files) stayed in storage outside every quota.
        var tag = "cap-" + Guid.NewGuid().ToString("N")[..8];
        var who = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "tuan@bluemail.test").Select(u => new { u.Id, u.TenantId }).SingleAsync());
        try
        {
            await Db(async db =>
            {
                var held = await db.Uploads.IgnoreQueryFilters().Where(u => u.UserId == who.Id && u.DeletedAt == null && u.ExpiresAt > DateTimeOffset.UtcNow)
                    .SumAsync(u => (long?)u.Length) ?? 0;
                var left = UploadService.MaxOpenBytes - held;
                for (var i = 0; left > 0; i++)
                {
                    var n = Math.Min(left, UploadService.MaxFileBytes);
                    db.Uploads.Add(new Upload { TenantId = who.TenantId, UserId = who.Id, FileName = $"{tag}-{i}", Length = n, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) });
                    left -= n;
                }

                return await db.SaveChangesAsync();
            });

            using var api = await Client("tuan@bluemail.test");
            var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
            create.Headers.Add("Tus-Resumable", "1.0.0");
            create.Headers.Add("Upload-Length", "11");
            create.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String("x.txt"u8.ToArray()));
            var refused = await api.SendAsync(create);
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("uploads_too_large");
        }
        finally
        {
            await Db(db => db.Uploads.IgnoreQueryFilters().Where(u => u.UserId == who.Id && u.FileName.StartsWith(tag)).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task A_whole_upload_whose_scan_was_cut_off_is_not_sent_until_it_is_scanned()
    {
        // BUG-318: the offset reached the length before the scan; a request that went away during the scan left a file that was
        // never scanned, and compose sent it (as an attachment or a public link) because only "Infected" was refused.
        var lan = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
        var file = Encoding.ASCII.GetBytes("an unscanned file " + Guid.NewGuid());
        var upload = new Upload
        {
            Id = Guid.NewGuid(), TenantId = lan.TenantId, UserId = lan.Id, FileName = "cut.txt", Length = file.Length, Offset = file.Length, Chunks = 1,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), ScanStatus = null,
        };
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<UploadStore>().PutChunkAsync(upload.TenantId, upload.Id, 0, file, default);
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            db.Uploads.Add(upload);
            await db.SaveChangesAsync();
        }

        using var api = await Client("lan@bluemail.test");
        object State() => new
        {
            to = new[] { new { name = (string?)null, address = "mei@bluemail.test" } }, subject = "cut scan", html = "<p>x</p>",
            attachments = new[] { new { kind = "upload", uploadId = upload.Id, fileName = "cut.txt", contentType = "text/plain", size = file.Length, inline = false } },
        };
        var refused = await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state = State() });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a file that was never scanned is not finished");
        (await refused.Content.ReadAsStringAsync()).Should().Contain("upload_incomplete");

        // Asked for several times while it is scanned (a browser that waited too long asks again): each gets its answer.
        var heads = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
        {
            var head = new HttpRequestMessage(HttpMethod.Head, $"/api/v1/uploads/{upload.Id:N}");
            head.Headers.Add("Tus-Resumable", "1.0.0");
            return api.SendAsync(head);
        }));
        heads.Select(h => h.StatusCode).Should().OnlyContain(s => (int)s < 300);
        (await Db(db => db.Uploads.IgnoreQueryFilters().Where(u => u.Id == upload.Id).Select(u => u.ScanStatus).SingleAsync())).Should().Be("Clean");

        var draftId = await SaveDraft(api, State());
        (await api.DeleteAsync($"/api/v1/mail/drafts/{draftId}")).EnsureSuccessStatusCode();
    }

    /// <summary>
    /// BUG-410: the part went to storage before the offset was claimed, so the PATCH that lost the race still overwrote the part the
    /// winner had stored (and that was scanned): a clean upload could hold other bytes, served by a large-file link without a scan.
    /// </summary>
    [Fact]
    public async Task Two_patches_at_the_same_offset_leave_the_bytes_of_the_one_accepted()
    {
        using var api = await Client("lan@bluemail.test");
        for (var trial = 0; trial < 12; trial++)
        {
            var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
            create.Headers.Add("Tus-Resumable", "1.0.0");
            create.Headers.Add("Upload-Length", "5");
            create.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String("race.txt"u8.ToArray()));
            var id = (await Data(await api.SendAsync(create))).GetProperty("id").GetGuid();

            Task<HttpResponseMessage> Patch(string text)
            {
                var r = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/uploads/{id:N}") { Content = new ByteArrayContent(Encoding.ASCII.GetBytes(text)) };
                r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/offset+octet-stream");
                r.Headers.Add("Tus-Resumable", "1.0.0");
                r.Headers.Add("Upload-Offset", "0");
                return api.SendAsync(r);
            }

            var a = Patch("AAAAA");
            var b = Patch("BBBBB");
            var both = await Task.WhenAll(a, b);
            var accepted = new[] { (both[0], "AAAAA"), (both[1], "BBBBB") }.Where(x => x.Item1.StatusCode == HttpStatusCode.NoContent).Select(x => x.Item2).ToList();
            accepted.Should().ContainSingle("only one PATCH can take the offset");
            (await api.GetStringAsync($"/api/v1/uploads/{id}/content")).Should().Be(accepted[0], "what was scanned is what is stored");
            (await api.DeleteAsync($"/api/v1/uploads/{id:N}")).IsSuccessStatusCode.Should().BeTrue();
        }
    }

    /// <summary>
    /// BUG-411: uploads past their two days were not counted, though a draft naming them keeps them stored (the collector leaves
    /// them): 20 GB more every two days, outside every quota.
    /// </summary>
    [Fact]
    public async Task Uploads_kept_by_a_draft_after_they_expire_still_count_toward_the_limit()
    {
        using var api = await Client("ngoc@bluemail.test");
        async Task<HttpResponseMessage> Create(long length)
        {
            var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
            create.Headers.Add("Tus-Resumable", "1.0.0");
            create.Headers.Add("Upload-Length", length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            create.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String("kept.bin"u8.ToArray()));
            return await api.SendAsync(create);
        }

        var first = await Create(1);
        first.IsSuccessStatusCode.Should().BeTrue();
        var id = (await Data(first)).GetProperty("id").GetGuid();
        try
        {
            // What two days and a draft naming it leave: expired, still stored, as big as the limit.
            await Db(db => db.Uploads.IgnoreQueryFilters().Where(u => u.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(u => u.ExpiresAt, DateTimeOffset.UtcNow.AddDays(-1)).SetProperty(u => u.Length, BlueMail.Application.Features.Sending.UploadService.MaxOpenBytes)));
            var more = await Create(1);
            more.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await more.Content.ReadAsStringAsync()).Should().Contain("uploads_too_large");
        }
        finally
        {
            await Db(db => db.Uploads.IgnoreQueryFilters().Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DeletedAt, DateTimeOffset.UtcNow)));
        }
    }

    [Fact]
    public async Task A_tus_part_with_a_wrong_checksum_is_refused_and_the_upload_resumes_from_where_it_was()
    {
        using var api = await Client("lan@bluemail.test");
        var options = await api.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/api/v1/uploads"));
        options.Headers.GetValues("Tus-Extension").Single().Split(',').Should().Contain("checksum");
        options.Headers.GetValues("Tus-Checksum-Algorithm").Single().Split(',').Should().Contain("sha1", "tus requires sha1");

        var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
        create.Headers.Add("Tus-Resumable", "1.0.0");
        create.Headers.Add("Upload-Length", "11");
        create.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String("ghi-chu.txt"u8.ToArray()));
        var id = (await Data(await api.SendAsync(create))).GetProperty("id").GetGuid();

        async Task<HttpResponseMessage> Patch(long offset, byte[] part, string? checksum)
        {
            var r = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/uploads/{id:N}") { Content = new ByteArrayContent(part) };
            r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/offset+octet-stream");
            r.Headers.Add("Tus-Resumable", "1.0.0");
            r.Headers.Add("Upload-Offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (checksum is not null)
            {
                r.Headers.Add("Upload-Checksum", checksum);
            }

            return await api.SendAsync(r);
        }

        async Task<long> Offset()
        {
            var head = new HttpRequestMessage(HttpMethod.Head, $"/api/v1/uploads/{id:N}");
            head.Headers.Add("Tus-Resumable", "1.0.0");
            return long.Parse((await api.SendAsync(head)).Headers.GetValues("Upload-Offset").Single(), System.Globalization.CultureInfo.InvariantCulture);
        }

        var first = "hello "u8.ToArray();
#pragma warning disable CA5350 // the tus checksum extension requires servers to accept sha1; an integrity check, not security
        string Sum(byte[] b) => Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(b));
#pragma warning restore CA5350
        ((int)(await Patch(0, first, "sha1 " + Sum("hellO "u8.ToArray()))).StatusCode).Should().Be(460, "the part was damaged on the way");
        (await Offset()).Should().Be(0);
        (await Patch(0, first, "crc32 AAAAAA==")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "an algorithm the server did not offer");
        (await Patch(0, first, "sha256 " + Sum(first))).StatusCode.Should().Be(HttpStatusCode.BadRequest, "a sha1-sized digest is not a sha256");
        (await Offset()).Should().Be(0);

        (await Patch(0, first, "sha1 " + Sum(first))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var rest = "world"u8.ToArray();
        (await Patch(6, rest, "SHA256 " + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(rest)))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Offset()).Should().Be(11);
        (await Data(await api.GetAsync($"/api/v1/uploads/{id}"))).GetProperty("offset").GetInt64().Should().Be(11);
    }

    private Task MakeDue(Guid outgoingId) => Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == outgoingId)
        .ExecuteUpdateAsync(o => o.SetProperty(x => x.SendAt, DateTimeOffset.UtcNow.AddSeconds(-1))));

    private OutgoingDispatcher Dispatcher => stack.Api.Services.GetRequiredService<OutgoingDispatcher>();

    private Task<int> CountMessages(string email, string rfcId, string label) => Db(db =>
        (from m in db.Messages.IgnoreQueryFilters()
         join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
         join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
         join ml in db.MessageLabels.IgnoreQueryFilters() on m.Id equals ml.MessageId
         join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
         where u.PrimaryEmail == email && m.RfcMessageId == rfcId && m.ExpungedAt == null && l.SystemKey == label
         select m.Id).CountAsync());

    [Fact]
    public async Task A_groups_posting_rules_hold_for_mail_from_inside_too()
    {
        // BUG-190: only the MX asked who may post; the web and mail programs reached a managers-only or moderated group's members.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        var address = $"quanly-{tag}@bluemail.test";
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", new
        {
            email = address, name = "Quản lý", description = (string?)null, whoCanPost = "MANAGERS", allowExternal = false, moderated = false,
        }))).GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = "tuan@bluemail.test", role = "MANAGER" })).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = "mei@bluemail.test", role = "MEMBER" })).EnsureSuccessStatusCode();

        // The web: refused (a delivery report), nothing reaches the members.
        using var ngoc = await Client("ngoc@bluemail.test");
        async Task<string> WebSend(string subject)
        {
            var draftId = await SaveDraft(ngoc, new { to = new[] { new { name = (string?)null, address } }, subject, html = "<p>x</p>" });
            var outgoingId = (await Data(await ngoc.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 }))).GetProperty("outgoingId").GetGuid();
            await MakeDue(outgoingId);
            await Dispatcher.RunOnceAsync(default);
            return (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId))).RfcMessageId.Trim('<', '>');
        }

        var refused = await WebSend("Managers only " + tag);
        (await CountMessages("mei@bluemail.test", refused, SystemLabels.Inbox)).Should().Be(0, "only managers post to this group");
        (await CountMessages("tuan@bluemail.test", refused, SystemLabels.Inbox)).Should().Be(0);

        // A mail program: refused before anything is stored.
        var ngocUser = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "ngoc@bluemail.test"));
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
            var login = new BlueMail.Application.Features.MailAccess.MailLogin(ngocUser.Id, ngocUser.TenantId, ngocUser.PrimaryEmail, "", null, null);
            var reply = await submit.SubmitAsync(login, [address], new MemoryStream(Encoding.ASCII.GetBytes(
                $"From: ngoc@bluemail.test\r\nTo: {address}\r\nSubject: program {tag}\r\nMessage-ID: <{Guid.NewGuid():N}@bluemail.test>\r\n\r\nx\r\n")), CancellationToken.None);
            reply.Code.Should().Be(550, reply.Text);
        }

        // A moderated group: the members' copies wait for a moderator.
        (await admin.PutAsJsonAsync($"/api/v1/admin/groups/{gid}", new { email = "", name = "Quản lý", description = (string?)null, whoCanPost = "ANYONE", allowExternal = false, moderated = true }))
            .EnsureSuccessStatusCode();
        var held = await WebSend("Moderated " + tag);
        (await CountMessages("mei@bluemail.test", held, SystemLabels.Inbox)).Should().Be(0, "a moderator lets it through first");
        (await Db(db => db.Quarantine.IgnoreQueryFilters().CountAsync(q => q.Subject == "Moderated " + tag && q.Reason == "group_moderation"))).Should().Be(1);
    }

    [Fact]
    public async Task Outside_members_of_a_group_get_what_is_sent_from_inside_and_what_a_moderator_lets_through()
    {
        // BUG-554: only the MX passed mail on to a group's outside members: what colleagues wrote on the web, in a mail program or as an
        // invitation never reached them, nor did a post a moderator let through; the sender saw "delivered".
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        using var ngoc = await Client("ngoc@bluemail.test");
        var (address, outside) = ($"duan-{tag}@bluemail.test", $"khach-{tag}@partner.test");
        object Group(bool moderated) => new { email = address, name = "Dự án", description = (string?)null, whoCanPost = "ANYONE", allowExternal = false, moderated };
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", Group(false)))).GetGuid();
        foreach (var member in new[] { "mei@bluemail.test", outside })
        {
            (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = member, role = "MEMBER" })).EnsureSuccessStatusCode();
        }

        Task<List<byte[]>> Out() => Db(db => db.OutboundMessages.IgnoreQueryFilters()
            .Join(db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Rcpt == outside), m => m.Id, r => r.OutboundMessageId, (m, _) => m.BlobSha256).ToListAsync());
        async Task WebSend(string subject)
        {
            var draftId = await SaveDraft(ngoc, new { to = new[] { new { name = (string?)null, address } }, subject, html = "<p>x</p>" });
            var outgoingId = (await Data(await ngoc.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 }))).GetProperty("outgoingId").GetGuid();
            await MakeDue(outgoingId);
            await Dispatcher.RunOnceAsync(default);
        }

        await WebSend("Web " + tag);
        (await Out()).Should().HaveCount(1, "mail written on the web reaches the outside member");

        var user = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "ngoc@bluemail.test"));
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
            var login = new BlueMail.Application.Features.MailAccess.MailLogin(user.Id, user.TenantId, user.PrimaryEmail, "", null, null);
            var reply = await submit.SubmitAsync(login, [address], new MemoryStream(Encoding.ASCII.GetBytes(
                $"From: ngoc@bluemail.test\r\nTo: {address}\r\nSubject: program {tag}\r\nMessage-ID: <{Guid.NewGuid():N}@bluemail.test>\r\n\r\nx\r\n")), CancellationToken.None);
            reply.Code.Should().Be(250, reply.Text);
        }

        (await Out()).Should().HaveCount(2, "so does mail from a mail program");

        var start = DateTimeOffset.UtcNow.AddDays(6);
        (await ngoc.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Meet " + tag, start, end = start.AddMinutes(30), allDay = false, timeZone = "UTC", attendees = new[] { new { name = (string?)null, address } },
        })).EnsureSuccessStatusCode();
        (await Out()).Should().HaveCount(3, "and an invitation");

        (await admin.PutAsJsonAsync($"/api/v1/admin/groups/{gid}", Group(true))).EnsureSuccessStatusCode();
        await WebSend("Moderated " + tag);
        (await Out()).Should().HaveCount(3, "a moderator lets it through first");
        var item = await Db(db => db.Quarantine.IgnoreQueryFilters().Where(q => q.Subject == "Moderated " + tag).Select(q => q.Id).SingleAsync());
        var before = await Out();
        (await admin.PostAsync($"/api/v1/admin/quarantine/{item}/release", null)).EnsureSuccessStatusCode();
        var after = await Out();
        after.Should().HaveCount(4, "released: the outside member gets it too");
        var sha = after.First(x => !before.Any(y => y.AsSpan().SequenceEqual(x)));
        await using (var scope = stack.ApiScope())
        {
            using var raw = new MemoryStream();
            await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(user.TenantId, sha, raw);
            Encoding.UTF8.GetString(raw.ToArray()).Should().Contain("Subject: Moderated " + tag);
        }

        await LeaveNothingQueuedAsync(outside);
    }

    /// <summary>Mail a test only checks was queued: the tests of the delivery worker, some with a clock days ahead, would deliver it.</summary>
    private Task LeaveNothingQueuedAsync(string rcpt) => Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Rcpt == rcpt)
        .ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, RecipientDeliveryStatus.Suppressed)));

    [Fact]
    public async Task What_the_organisation_refuses_to_send_leaves_no_sent_copy_and_does_not_leave_as_an_invitation_or_forward()
    {
        // BUG-558: the web's copy in Sent said "sent" of a message the rule refused (BUG-509 was the mail programs' part).
        // BUG-559: invitations and automatic forwards did not ask the outbound rules at all.
        var word = "secret-" + Guid.NewGuid().ToString("N")[..8];
        var outside = $"{word}@partner.test";
        using var admin = await Client("lan@bluemail.test");
        using var ngoc = await Client("ngoc@bluemail.test");
        var user = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "ngoc@bluemail.test"));
        async Task<Guid> Rule(string address) => (await Data(await admin.PostAsJsonAsync("/api/v1/admin/routing-rules", new
        {
            name = word, direction = "OUTBOUND", condition = new { subjectContains = word }, action = new { type = "REJECT", address }, isEnabled = true,
        }))).GetGuid();
        var rule = await Rule("");
        Task<int> Out() => Db(db => db.OutboundRecipients.IgnoreQueryFilters().CountAsync(r => r.Rcpt == outside));
        try
        {
            var draftId = await SaveDraft(ngoc, new { to = new[] { new { name = (string?)null, address = outside } }, subject = word, html = "<p>x</p>" });
            var outgoingId = (await Data(await ngoc.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 }))).GetProperty("outgoingId").GetGuid();
            await MakeDue(outgoingId);
            await Dispatcher.RunOnceAsync(default);
            var rfcId = (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId))).RfcMessageId.Trim('<', '>');
            (await Out()).Should().Be(0);
            (await CountMessages("ngoc@bluemail.test", rfcId, SystemLabels.Sent)).Should().Be(0, "it was not sent");

            var start = DateTimeOffset.UtcNow.AddDays(6);
            await ngoc.PostAsJsonAsync("/api/v1/calendar/events", new
            {
                summary = word, start, end = start.AddMinutes(30), allDay = false, timeZone = "UTC", attendees = new[] { new { name = (string?)null, address = outside } },
            });
            (await Out()).Should().Be(0, "the rule holds for an invitation");

            await using var scope = stack.ApiScope();
            var mail = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Rules.SystemMail>();
            Task<bool> Forward(string subject) => mail.SendAsync(user.TenantId, user.Id, "srs@bluemail.test", outside, Encoding.ASCII.GetBytes(
                $"From: x@partner.test\r\nTo: ngoc@bluemail.test\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid():N}@partner.test>\r\n\r\nx\r\n"),
                notification: false, null, null, default, postedBy: user.PrimaryEmail);
            (await Forward(word)).Should().BeFalse("and for a forward");
            (await Out()).Should().Be(0);
            (await Forward("ordinary")).Should().BeTrue();
            (await Out()).Should().Be(1);
        }
        finally
        {
            await LeaveNothingQueuedAsync(outside);
            await admin.DeleteAsync($"/api/v1/admin/routing-rules/{rule}");
        }
    }

    [Fact]
    public async Task A_routing_rule_takes_only_a_plain_address()
    {
        // BUG-560: "Archive <a@b>" was taken and never matched a recipient: the archive copies went nowhere.
        using var admin = await Client("lan@bluemail.test");
        async Task<HttpResponseMessage> Save(string address) => await admin.PostAsJsonAsync("/api/v1/admin/routing-rules", new
        {
            name = "archive", direction = "INBOUND", condition = new { subjectContains = Guid.NewGuid().ToString("N") }, action = new { type = "BCC", address }, isEnabled = true,
        });
        (await Save("Archive <lan@bluemail.test>")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var ok = await Save(" lan@bluemail.test ");
        await admin.DeleteAsync($"/api/v1/admin/routing-rules/{(await Data(ok)).GetGuid()}");

        // The same for a blocked sender ("blocked", and the mail kept coming) and a forwarding address.
        (await admin.PostAsJsonAsync("/api/v1/mail/blocked", new { addressOrDomain = "Boss <boss@partner.test>" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = "Me <me@partner.test>" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_domain_not_yet_verified_does_not_open_a_group_to_its_senders()
    {
        // BUG-556: a domain only added to the organisation made its real owners "inside" for the groups' posting rules.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        var domain = $"claimed-{tag}.test";
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", new
        {
            email = $"noibo-{tag}@bluemail.test", name = "Nội bộ", description = (string?)null, whoCanPost = "DOMAIN", allowExternal = false, moderated = false,
        }))).GetGuid();
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var tenant = await db.Groups.IgnoreQueryFilters().Where(g => g.Id == gid).Select(g => g.TenantId).SingleAsync();
        var row = db.Domains.Add(new BlueMail.Domain.Tenants.TenantDomain { TenantId = tenant, Domain = domain }).Entity;
        await db.SaveChangesAsync();
        var posting = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Directory.GroupPosting>();
        try
        {
            (await posting.CheckAsync(tenant, gid, "x@" + domain, default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Refuse);
            row.VerifiedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            (await posting.CheckAsync(tenant, gid, "x@" + domain, default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Allow);
        }
        finally
        {
            await db.Domains.IgnoreQueryFilters().Where(d => d.Domain == domain).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task A_large_message_from_a_mail_program_waits_for_the_memory_budget()
    {
        // BUG-272: every large message was taken in at once; twenty at a time ran the submission container (256 MiB) out of memory.
        var ngocUser = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "ngoc@bluemail.test"));
        var tag = Guid.NewGuid().ToString("N")[..8];
        var raw = Encoding.ASCII.GetBytes($"From: ngoc@bluemail.test\r\nTo: mei@bluemail.test\r\nSubject: large {tag}\r\nMessage-ID: <{Guid.NewGuid():N}@bluemail.test>\r\n\r\n"
                                          + string.Concat(Enumerable.Repeat(new string('x', 998) + "\r\n", 1100)));
        var held = await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(long.MaxValue, default); // the whole budget
        Task<SubmissionReply> sending;
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        try
        {
            var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
            var login = new BlueMail.Application.Features.MailAccess.MailLogin(ngocUser.Id, ngocUser.TenantId, ngocUser.PrimaryEmail, "", null, null);
            sending = submit.SubmitAsync(login, ["mei@bluemail.test"], new MemoryStream(raw), CancellationToken.None);
            await Task.Delay(1500);
            sending.IsCompleted.Should().BeFalse("the budget is held");
        }
        finally
        {
            held.Dispose();
        }

        (await sending.WaitAsync(TimeSpan.FromSeconds(60))).Code.Should().Be(250);
    }

    [Fact]
    public async Task Our_recipients_copies_carry_the_scan_of_their_files()
    {
        // BUG-267: a copy delivered directly to someone here had every file UNSCANNED (a "suspicious" warning was lost).
        var tag = Guid.NewGuid().ToString("N")[..8];
        var ngocUser = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "ngoc@bluemail.test"));
        Task<List<VirusStatus>> StatusesOf(string subject) => Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                                                         join a in db.Attachments.IgnoreQueryFilters() on m.Id equals a.MessageId
                                                                         where m.Subject == subject && m.TenantId == ngocUser.TenantId
                                                                         select a.VirusStatus).ToListAsync());

        // The web: an uploaded file.
        var file = Encoding.ASCII.GetBytes("an ordinary report " + tag);
        var upload = new BlueMail.Domain.Mail.Upload
        {
            Id = Guid.NewGuid(), TenantId = ngocUser.TenantId, UserId = ngocUser.Id, FileName = "report.txt", Length = file.Length, Offset = file.Length, Chunks = 1,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), ScanStatus = "Clean",
        };
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.UploadStore>().PutChunkAsync(upload.TenantId, upload.Id, 0, file, default);
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            db.Uploads.Add(upload);
            await db.SaveChangesAsync();
        }

        using var ngoc = await Client("ngoc@bluemail.test");
        var web = "web " + tag;
        var draftId = await SaveDraft(ngoc, new
        {
            to = new[] { new { name = (string?)null, address = "mei@bluemail.test" } }, subject = web, html = "<p>x</p>",
            attachments = new[] { new { kind = "upload", uploadId = upload.Id, fileName = "report.txt", contentType = "text/plain", size = file.Length, inline = false } },
        });
        var outgoingId = (await Data(await ngoc.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 }))).GetProperty("outgoingId").GetGuid();
        await MakeDue(outgoingId);
        await Dispatcher.RunOnceAsync(default);
        (await StatusesOf(web)).Should().Equal([VirusStatus.Clean, VirusStatus.Clean], "the Sent copy and mei's copy");

        // A mail program.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
            var login = new BlueMail.Application.Features.MailAccess.MailLogin(ngocUser.Id, ngocUser.TenantId, ngocUser.PrimaryEmail, "", null, null);
            var reply = await submit.SubmitAsync(login, ["mei@bluemail.test"], new MemoryStream(Encoding.ASCII.GetBytes(
                $"From: ngoc@bluemail.test\r\nTo: mei@bluemail.test\r\nSubject: program {tag}\r\nMessage-ID: <{Guid.NewGuid():N}@bluemail.test>\r\nMIME-Version: 1.0\r\n" +
                "Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nx\r\n--b\r\nContent-Type: application/pdf\r\n" +
                "Content-Disposition: attachment; filename=\"r.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\n" + Convert.ToBase64String(file) + "\r\n--b--\r\n")),
                CancellationToken.None);
            reply.Code.Should().Be(250, reply.Text);
        }

        (await StatusesOf("program " + tag)).Should().Contain(VirusStatus.Clean).And.NotContain(VirusStatus.Unscanned);
    }

    [Fact]
    public async Task A_message_carries_attachments_up_to_a_bound_and_the_rest_go_as_links()
    {
        // BUG-285: every attachment was built into the message in memory, in the API (draft saves) and twice in the outbound
        // process (sends): 100 attachments of 25 MB, or one upload of 2 GB in a draft, ran them out of memory. The uploads here
        // declare their sizes; their stored content is small.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var ngocUser = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "ngoc@bluemail.test"));
        async Task<Guid> Upload(string name, long declared)
        {
            var bytes = Encoding.ASCII.GetBytes(name + " " + tag);
            var u = new Upload
            {
                Id = Guid.NewGuid(), TenantId = ngocUser.TenantId, UserId = ngocUser.Id, FileName = name, Length = declared, Offset = declared, Chunks = 1,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), ScanStatus = "Clean",
            };
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<UploadStore>().PutChunkAsync(u.TenantId, u.Id, 0, bytes, default);
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            db.Uploads.Add(u);
            await db.SaveChangesAsync();
            return u.Id;
        }

        const long Mb = 1024 * 1024;
        object File(Guid id, string name, long size, bool inline = false) =>
            new { kind = "upload", uploadId = id, fileName = name, contentType = "application/octet-stream", size, inline };
        Task<List<string?>> FilesOf(Guid messageId) => Db(db => db.Attachments.IgnoreQueryFilters().Where(a => a.MessageId == messageId)
            .OrderBy(a => a.FileName).Select(a => a.FileName).ToListAsync());

        using var ngoc = await Client("ngoc@bluemail.test");

        // A draft keeps a file of 2 GB in its state; its copy in Drafts names it instead of carrying it.
        var huge = await Upload("huge.bin", 2L * 1024 * Mb);
        var small = await Upload("small.txt", 1 * Mb);
        var draftId = await SaveDraft(ngoc, new
        {
            to = new[] { new { name = (string?)null, address = "mei@bluemail.test" } }, subject = "draft " + tag, html = "<p>x</p>",
            attachments = new[] { File(small, "small.txt", 1 * Mb), File(huge, "huge.bin", 2L * 1024 * Mb) },
        });
        var draftMessage = await Db(db => db.Drafts.IgnoreQueryFilters().Where(d => d.Id == draftId).Select(d => d.MessageId!.Value).SingleAsync());
        (await FilesOf(draftMessage)).Should().Equal("small.txt");

        // Sent: files go as links once the message would pass 25 MB with them.
        var a = await Upload("a.bin", 12 * Mb);
        var b = await Upload("b.bin", 12 * Mb);
        var c = await Upload("c.bin", 12 * Mb);
        var subject = "links " + tag;
        var sendId = await SaveDraft(ngoc, new
        {
            to = new[] { new { name = (string?)null, address = "mei@bluemail.test" } }, subject, html = "<p>x</p>",
            attachments = new[] { File(a, "a.bin", 12 * Mb), File(b, "b.bin", 12 * Mb), File(c, "c.bin", 12 * Mb) },
        });
        var outgoingId = (await Data(await ngoc.PostAsJsonAsync($"/api/v1/mail/drafts/{sendId}/send", new { undoSeconds = 0 }))).GetProperty("outgoingId").GetGuid();
        await MakeDue(outgoingId);
        await Dispatcher.RunOnceAsync(default);
        var received = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                       join bx in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals bx.Id
                                       join u in db.Users.IgnoreQueryFilters() on bx.OwnerId equals u.Id
                                       where m.Subject == subject && u.PrimaryEmail == "mei@bluemail.test"
                                       select m.Id).SingleAsync());
        (await FilesOf(received)).Should().Equal("a.bin", "b.bin");
        (await Db(db => db.LargeAttachments.IgnoreQueryFilters().CountAsync(x => x.UserId == ngocUser.Id && x.FileName == "c.bin"))).Should().BeGreaterThan(0);

        // What cannot become a link (inline images) has a bound: the draft is refused with a code.
        var i1 = await Upload("i1.png", 30 * Mb);
        var i2 = await Upload("i2.png", 30 * Mb);
        var refused = await ngoc.PostAsJsonAsync("/api/v1/mail/drafts", new
        {
            state = new
            {
                to = new[] { new { name = (string?)null, address = "mei@bluemail.test" } }, subject = "inline " + tag,
                html = $"<p><img src=\"cid:{i1:N}@upload\"><img src=\"cid:{i2:N}@upload\"></p>", // in the text: others are not sent (BUG-667)
                attachments = new[] { File(i1, "i1.png", 30 * Mb, inline: true), File(i2, "i2.png", 30 * Mb, inline: true) },
            },
        });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("message_too_large");
    }

    [Fact]
    public async Task The_memory_a_send_needs_comes_from_the_stored_files_not_the_sizes_in_the_draft()
    {
        // BUG-287: the sending process reserved memory by the sizes the client wrote into the draft; a draft that said 0 took
        // 50 MB past the budget (256 MiB outbound in production).
        var ngocUser = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "ngoc@bluemail.test"));
        var upload = new Upload
        {
            Id = Guid.NewGuid(), TenantId = ngocUser.TenantId, UserId = ngocUser.Id, FileName = "said-nothing.bin", Length = 12L * 1024 * 1024,
            Offset = 12L * 1024 * 1024, Chunks = 1, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), ScanStatus = "Clean",
        };
        await Db(async db =>
        {
            db.Uploads.Add(upload);
            return await db.SaveChangesAsync();
        });
        var state = new DraftState { Attachments = [new DraftAttachment("upload", upload.Id, null, null, "said-nothing.bin", "application/octet-stream", 0)] };
        state.Attachments.Sum(a => a.Size).Should().Be(0, "what the client says");
        await using var scope = stack.ApiScope();
        var mailboxId = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == ngocUser.Id).Select(m => m.Id).FirstAsync());
        var access = await scope.ServiceProvider.GetRequiredService<PgMailStore>().OpenAsync(ngocUser.TenantId, ngocUser.Id, mailboxId, default);
        (await scope.ServiceProvider.GetRequiredService<MimeComposer>().EmbeddedBytesAsync(access, state, default)).Should().Be(12L * 1024 * 1024);
        // BUG-400: another person's upload id says nothing about its size (the send could not read it either).
        var other = PgMailStore.SystemAccess(ngocUser.TenantId, mailboxId);
        (await scope.ServiceProvider.GetRequiredService<MimeComposer>().EmbeddedBytesAsync(other, state, default)).Should().Be(0);
    }

    [Fact]
    public async Task A_mail_program_cannot_send_known_malware_to_anyone()
    {
        // BUG-264: the web scans uploads and the MX every message, but mail from a mail program reached our own people directly
        // without a scan. A harmless file stands in for malware: its hash goes into the known-malware list.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var file = Encoding.ASCII.GetBytes("bluemail test file " + tag + " " + Guid.NewGuid());
        stack.BlueIdApi.Services.GetRequiredService<BlueMail.Scanner.MalwareHashList>()
            .Add([BlueMail.Scanner.Sha256Value.From(System.Security.Cryptography.SHA256.HashData(file))]);
        var ngocUser = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "ngoc@bluemail.test"));
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var login = new BlueMail.Application.Features.MailAccess.MailLogin(ngocUser.Id, ngocUser.TenantId, ngocUser.PrimaryEmail, "", null, null);
        var id = $"{Guid.NewGuid():N}@bluemail.test";
        var reply = await submit.SubmitAsync(login, ["mei@bluemail.test"], new MemoryStream(Encoding.ASCII.GetBytes(
            $"From: ngoc@bluemail.test\r\nTo: mei@bluemail.test\r\nSubject: invoice {tag}\r\nMessage-ID: <{id}>\r\nMIME-Version: 1.0\r\n" +
            $"Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nsee file\r\n--b\r\n" +
            $"Content-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"invoice.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
            Convert.ToBase64String(file) + "\r\n--b--\r\n")), CancellationToken.None);
        reply.Code.Should().Be(554, reply.Text);
        (await CountMessages("mei@bluemail.test", id, SystemLabels.Inbox)).Should().Be(0);
        (await CountMessages("ngoc@bluemail.test", id, SystemLabels.Sent)).Should().Be(0, "refused before anything is stored");
    }

    [Fact]
    public async Task Mail_from_another_organisation_here_meets_the_recipients_inbound_rules()
    {
        // BUG-262: mail between two organisations of the platform is delivered directly, and skipped the recipient organisation's
        // inbound routing rules, blocked file types and sender block list that its MX applies to everyone else.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        async Task<Guid> Rule(string subject, string type) => (await Data(await admin.PostAsJsonAsync("/api/v1/admin/routing-rules", new
        {
            name = type + " " + tag, direction = "INBOUND", condition = new { subjectContains = subject }, action = new { type }, isEnabled = true,
        }))).GetGuid();
        var (group, outside) = ($"nhom-{tag}@bluemail.test", $"khach-{tag}@partner.test");
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups",
            new { email = group, name = "Nhóm", description = (string?)null, whoCanPost = "ANYONE", allowExternal = true, moderated = false }))).GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = outside, role = "MEMBER" })).EnsureSuccessStatusCode();
        var toGroup = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/routing-rules", new
        {
            name = "group " + tag, direction = "INBOUND", condition = new { subjectContains = "group-" + tag }, action = new { type = "REDIRECT", address = group }, isEnabled = true,
        }))).GetGuid();
        var rules = new[] { await Rule("reject-" + tag, "REJECT"), await Rule("hold-" + tag, "QUARANTINE"), toGroup };
        try
        {
            using var tomas = await Client("tomas@acme.test");
            async Task<string> WebSend(HttpClient from, string subject)
            {
                var draftId = await SaveDraft(from, new { to = new[] { new { name = (string?)null, address = "mei@bluemail.test" } }, subject, html = "<p>x</p>" });
                var outgoingId = (await Data(await from.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 }))).GetProperty("outgoingId").GetGuid();
                await MakeDue(outgoingId);
                await Dispatcher.RunOnceAsync(default);
                return (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId))).RfcMessageId.Trim('<', '>');
            }

            (await CountMessages("mei@bluemail.test", await WebSend(tomas, "ok-" + tag), SystemLabels.Inbox)).Should().Be(1, "no rule matches");
            (await CountMessages("mei@bluemail.test", await WebSend(tomas, "reject-" + tag), SystemLabels.Inbox)).Should().Be(0, "the organisation rejects it");
            (await CountMessages("mei@bluemail.test", await WebSend(tomas, "hold-" + tag), SystemLabels.Inbox)).Should().Be(0, "the organisation holds it");
            (await Db(db => db.Quarantine.IgnoreQueryFilters().CountAsync(q => q.Subject == "hold-" + tag && q.Reason == "routing_rule"))).Should().Be(1);

            // BUG-741: a rule that sends mail to a group left its outside members out.
            var id = await WebSend(tomas, "group-" + tag);
            (await CountMessages("mei@bluemail.test", id, SystemLabels.Inbox)).Should().Be(0, "redirected");
            (await Db(db => db.OutboundRecipients.IgnoreQueryFilters().CountAsync(r => r.Rcpt == outside))).Should().Be(1);

            // Inside one organisation the rules are not inbound.
            using var ngoc = await Client("ngoc@bluemail.test");
            (await CountMessages("mei@bluemail.test", await WebSend(ngoc, "reject-" + tag), SystemLabels.Inbox)).Should().Be(1);

            // A mail program of the other organisation: refused before anything is stored.
            var tomasUser = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "tomas@acme.test"));
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
            var login = new BlueMail.Application.Features.MailAccess.MailLogin(tomasUser.Id, tomasUser.TenantId, tomasUser.PrimaryEmail, "", null, null);
            var reply = await submit.SubmitAsync(login, ["mei@bluemail.test"], new MemoryStream(Encoding.ASCII.GetBytes(
                $"From: tomas@acme.test\r\nTo: mei@bluemail.test\r\nSubject: reject-{tag} program\r\nMessage-ID: <{Guid.NewGuid():N}@acme.test>\r\n\r\nx\r\n")), CancellationToken.None);
            reply.Code.Should().Be(550, reply.Text);
        }
        finally
        {
            foreach (var id in rules)
            {
                await admin.DeleteAsync($"/api/v1/admin/routing-rules/{id}");
            }

            await Db(db => db.Quarantine.IgnoreQueryFilters().Where(q => q.Subject == "hold-" + tag).ExecuteDeleteAsync());
            await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Rcpt == outside)
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, BlueMail.Domain.Mail.RecipientDeliveryStatus.Suppressed))); // not other tests' to deliver
            await admin.DeleteAsync($"/api/v1/admin/groups/{gid}");
        }
    }

    [Fact]
    public async Task Mail_to_myself_arrives_in_my_inbox_as_well_as_sent_once_even_when_dispatched_again()
    {
        // BUG-120: the Sent copy has the same Message-ID, so the inbox copy was taken for an earlier delivery and skipped.
        using var api = await Client("priya@acme.test");
        var draftId = await SaveDraft(api, new
        {
            to = new[] { new { name = (string?)null, address = "priya@acme.test" }, new { name = (string?)null, address = "tomas@acme.test" } },
            subject = "Ghi chú cho mình " + Guid.NewGuid().ToString("N")[..8], html = "<p>Nhớ gọi lại</p>",
        });
        var send = await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 }));
        var outgoingId = send.GetProperty("outgoingId").GetGuid();
        await MakeDue(outgoingId);
        await Dispatcher.RunOnceAsync(default);
        // A crash after submitting: the next dispatcher must not add a third copy.
        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == outgoingId).ExecuteUpdateAsync(o => o
            .SetProperty(x => x.Status, OutgoingStatus.Submitting).SetProperty(x => x.ClaimedAt, DateTimeOffset.UtcNow.AddMinutes(-10))));
        await Dispatcher.RunOnceAsync(default);

        var rfcId = (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId))).RfcMessageId.Trim('<', '>');
        (await CountMessages("priya@acme.test", rfcId, SystemLabels.Sent)).Should().Be(1);
        (await CountMessages("priya@acme.test", rfcId, SystemLabels.Inbox)).Should().Be(1, "as in Outlook: one copy in Sent Items, one in the Inbox");
        (await CountMessages("tomas@acme.test", rfcId, SystemLabels.Inbox)).Should().Be(1);
    }

    [Fact]
    public async Task Mail_to_myself_from_a_mail_program_arrives_in_my_inbox_once()
    {
        // As BUG-120 on the web: the sender's own mailbox was left out, by address and in a group, and the trace said "delivered".
        var lan = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == lan.Id && m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null).Select(m => m.Id).SingleAsync());
        var group = $"self-{Guid.NewGuid().ToString("N")[..8]}@bluemail.test";
        using var admin = await Client("lan@bluemail.test");
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", new
        {
            email = group, name = group, description = (string?)null, whoCanPost = "ANYONE", allowExternal = false, moderated = false,
        }))).GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = "lan@bluemail.test", role = "MEMBER" })).EnsureSuccessStatusCode();
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var login = new BlueMail.Application.Features.MailAccess.MailLogin(lan.Id, lan.TenantId, lan.PrimaryEmail, "", null, null);
        foreach (var (to, draft) in new[] { ("lan@bluemail.test", false), (group, false), ("lan@bluemail.test", true) })
        {
            var rfc = Guid.NewGuid().ToString("N") + "@bluemail.test";
            var raw = Encoding.ASCII.GetBytes($"From: lan@bluemail.test\r\nTo: {to}\r\nSubject: note to self\r\nMessage-ID: <{rfc}>\r\n\r\nx\r\n");
            if (draft)
            {
                await OutgoingDispatcher.DeliverRawAsync(scope.ServiceProvider.GetRequiredService<PgMailStore>(), lan.TenantId, raw, new MailboxDelivery(mailbox, [SystemLabels.Drafts]), default);
            }

            for (var k = 0; k < 2; k++) // a program that did not hear the answer submits again
            {
                (await submit.SubmitAsync(login, [to], new MemoryStream(raw), CancellationToken.None)).Code.Should().Be(250);
                (await CountMessages("lan@bluemail.test", rfc, SystemLabels.Sent), await CountMessages("lan@bluemail.test", rfc, SystemLabels.Inbox)).Should().Be((1, 1), to);
            }
        }
    }

    [Fact]
    public async Task A_colleague_whose_mailbox_is_not_ready_gets_the_message_when_it_is()
    {
        // Not ready, or BlueID away: the web said "550 No such user here" at once, where the MX and submission say 450.
        var tid = Guid.NewGuid().ToString();
        var domain = $"n{Guid.NewGuid():N}"[..12] + ".bid.test";
        await stack.PushBlueIdEventAsync(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }));
        var lan = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "lan@" + domain, [], ["mail.standard"]);
        var minh = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "minh@" + domain, [], ["mail.standard"]);
        var never = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "never@" + domain, [], ["mail.standard"]);
        stack.BlueId.AddAddress(minh.Email, minh);
        stack.BlueId.AddAddress(never.Email, never);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(lan.Sub, lan.Tid, lan.Email));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var dispatcher = stack.BlueIdApi.Services.GetRequiredService<OutgoingDispatcher>();
        async Task<(Guid Id, string Rfc)> Queue(string to)
        {
            var draft = await SaveDraft(api, new { from = lan.Email, to = new[] { new { address = to } }, subject = "soon", html = "<p>x</p>" });
            var id = (await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draft}/send", new { undoSeconds = 0 }))).GetProperty("outgoingId").GetGuid();
            await MakeDue(id);
            return (id, (await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).Select(o => o.RfcMessageId).SingleAsync())).Trim('<', '>'));
        }

        Task<OutgoingStatus> Status(Guid id) => Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).Select(o => o.Status).SingleAsync());
        var (first, rfc) = await Queue(minh.Email);
        var round = () => dispatcher.RunOnceAsync(default);
        await round.Should().ThrowAsync<InvalidOperationException>("it is tried again");
        (await Status(first), await FailureNotices(rfc)).Should().Be((OutgoingStatus.Submitting, 0));
        using (var minhApi = stack.BlueIdClient(stack.BlueId.UserToken(minh.Sub, minh.Tid, minh.Email)))
        {
            (await minhApi.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        }

        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == first).ExecuteUpdateAsync(o => o.SetProperty(x => x.ClaimedAt, DateTimeOffset.UtcNow.AddHours(-1))));
        await round();
        (await Status(first), await CountMessages(minh.Email, rfc, "INBOX"), await FailureNotices(rfc)).Should().Be((OutgoingStatus.Submitted, 1, 0));

        // Still not after an hour: its sender hears of it, in the words the others use.
        var (second, rfc2) = await Queue(never.Email);
        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == second).ExecuteUpdateAsync(o => o.SetProperty(x => x.Attempts, OutgoingDispatcher.MaxMailboxAttempts - 1)));
        await round();
        (await Status(second), await FailureNotices(rfc2)).Should().Be((OutgoingStatus.Submitted, 1));
        (await Db(db => db.MailLog.IgnoreQueryFilters().Where(l => l.RfcMessageId == rfc2 && l.Rcpt == never.Email).Select(l => l.SmtpResponse).SingleAsync())).Should().StartWith("450 4.2.1");
    }

    [Fact]
    public async Task An_invitation_to_a_colleague_whose_mailbox_is_not_ready_waits_for_it()
    {
        // BlueID away, or before the first sign-in: the meeting was saved, the invitation gone, and nobody was told.
        var (lan, minh, never) = await NewOrganisationAsync();
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(lan.Sub, lan.Tid, lan.Email));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        await PostponeQueueAsync();
        var title = "Wait " + Guid.NewGuid().ToString("N")[..8];
        var start = DateTimeOffset.UtcNow.AddDays(3);
        await Data(await api.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = (string?)null, address = minh.Email }, new { name = (string?)null, address = never.Email } },
        }));
        var sent = await Db(db => (from m in db.OutboundMessages.IgnoreQueryFilters() join r in db.OutboundRecipients.IgnoreQueryFilters() on m.Id equals r.OutboundMessageId
                                   where m.EnvelopeFrom == lan.Email select new { r.Rcpt, m.Id, m.RfcMessageId }).ToListAsync());
        sent.Select(x => x.Rcpt).Should().BeEquivalentTo(minh.Email, never.Email);
        var (his, hers) = (sent.Single(x => x.Rcpt == minh.Email), sent.Single(x => x.Rcpt == never.Email));

        await using var mx = new FakeMx();
        var now = DateTimeOffset.UtcNow.AddMinutes(2);
        using var worker = Worker(mx, () => now);
        (await worker.RunOnceAsync(default)).Should().Be(2);
        var row = (await Recipients(his.Id)).Single();
        (row.Status, row.LastResponse, mx.Received.Count).Should().Be((RecipientDeliveryStatus.Deferred, "450 4.2.1 Mailbox not ready", 0));
        using (var minhApi = stack.BlueIdClient(stack.BlueId.UserToken(minh.Sub, minh.Tid, minh.Email)))
        {
            (await minhApi.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        }

        now = now.AddMinutes(10);
        await worker.RunOnceAsync(default);
        (await Recipients(his.Id)).Single().Status.Should().Be(RecipientDeliveryStatus.Delivered);
        (await CountMessages(minh.Email, his.RfcMessageId!, "INBOX"), mx.Received.Count).Should().Be((1, 0), "delivered here, not by MX");
        (await Db(db => db.InviteMessages.IgnoreQueryFilters().CountAsync(x => db.Messages.IgnoreQueryFilters().Any(m => m.Id == x.MessageId && m.RfcMessageId == his.RfcMessageId))))
            .Should().Be(1, "an invitation like any other");

        // Never ready: the organizer hears of it, as of mail to anybody else.
        now = now.AddDays(6);
        await worker.RunOnceAsync(default);
        (await Recipients(hers.Id)).Single().Status.Should().Be(RecipientDeliveryStatus.Expired);
        (await FailureNotices(hers.RfcMessageId!)).Should().Be(1);
    }

    [Fact]
    public async Task A_mail_programs_message_to_a_colleague_whose_mailbox_is_not_ready_waits_for_it()
    {
        // Taken at RCPT, then BlueID went away: the web tries again, here the sender got a failure notice at once.
        var (lan, minh, _) = await NewOrganisationAsync();
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(lan.Sub, lan.Tid, lan.Email));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        await PostponeQueueAsync();
        var me = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == lan.Email));
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var rfc = Guid.NewGuid().ToString("N") + "@program.test";
        var raw = Encoding.ASCII.GetBytes($"From: {lan.Email}\r\nTo: {minh.Email}\r\nSubject: soon\r\nMessage-ID: <{rfc}>\r\n\r\nx\r\n");
        for (var i = 0; i < 2; i++) // a program that did not hear the answer submits again
        {
            (await submit.SubmitAsync(new BlueMail.Application.Features.MailAccess.MailLogin(me.Id, me.TenantId, lan.Email, "", null, null), [minh.Email], new MemoryStream(raw), default))
                .Code.Should().Be(250);
        }

        (await FailureNotices(rfc)).Should().Be(0);
        var id = await Db(db => db.OutboundMessages.IgnoreQueryFilters().Where(m => m.RfcMessageId == rfc).Select(m => m.Id).SingleAsync());
        using (var minhApi = stack.BlueIdClient(stack.BlueId.UserToken(minh.Sub, minh.Tid, minh.Email)))
        {
            (await minhApi.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        }

        await using var mx = new FakeMx();
        using var worker = Worker(mx, () => DateTimeOffset.UtcNow.AddMinutes(2));
        (await worker.RunOnceAsync(default)).Should().Be(1);
        (await Recipients(id)).Single().Status.Should().Be(RecipientDeliveryStatus.Delivered);
        (await CountMessages(minh.Email, rfc, "INBOX"), mx.Received.Count, await FailureNotices(rfc)).Should().Be((1, 0, 0));
    }

    /// <summary>An organisation of its own at the test BlueID; the second and third person have no mailbox before they sign in.</summary>
    private async Task<(FakeBlueId.Person Lan, FakeBlueId.Person Minh, FakeBlueId.Person Never)> NewOrganisationAsync()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"n{Guid.NewGuid():N}"[..12] + ".bid.test";
        await stack.PushBlueIdEventAsync(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }));
        FakeBlueId.Person Person(string name) => new(Guid.NewGuid().ToString(), tid, name + "@" + domain, [], ["mail.standard"]);
        var people = (Person("lan"), Person("minh"), Person("never"));
        stack.BlueId.AddAddress(people.Item2.Email, people.Item2);
        stack.BlueId.AddAddress(people.Item3.Email, people.Item3);
        return people;
    }

    /// <summary>What other tests left in the queue is not due while this one looks at it.</summary>
    private Task PostponeQueueAsync() => Db(db => db.OutboundRecipients.IgnoreQueryFilters()
        .Where(r => r.Status == RecipientDeliveryStatus.Queued || r.Status == RecipientDeliveryStatus.Deferred)
        .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddDays(30))));

    [Fact]
    public async Task A_send_that_does_not_happen_takes_nothing_of_the_days_allowance()
    {
        using var api = await Client("priya@acme.test");
        var person = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "priya@acme.test").Select(u => u.Id).SingleAsync());
        await using var scope = stack.ApiScope();
        var valkey = scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        async Task<int> Used() => (int)await valkey.StringGetAsync($"bm:sendlimit:person:{DateTime.UtcNow:yyyyMMdd}:{person:N}");
        var draft = await SaveDraft(api, new { to = new[] { new { address = "tomas@acme.test" }, new { address = "amara@acme.test" } }, subject = "allowance", html = "<p>x</p>" });
        var before = await Used();
        foreach (var body in new object[] { new { undoSeconds = 30 }, new { scheduleAt = DateTimeOffset.UtcNow.AddHours(3) } })
        {
            var sent = await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draft}/send", body));
            (await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draft}/send", body)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await Used()).Should().Be(before + 2, "a second click sends nothing");
            var cancel = $"/api/v1/mail/outgoing/{sent.GetProperty("outgoingId").GetGuid()}/cancel";
            await Data(await api.PostAsync(cancel, null));
            await api.PostAsync(cancel, null);
            (await Used()).Should().Be(before, "taken back, once");
        }
    }

    [Fact]
    public async Task Send_undo_resend_and_crash_safe_dispatch_never_duplicates()
    {
        using var api = await Client("priya@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var draftId = await SaveDraft(api, new
        {
            to = new[] { new { name = (string?)"Tomáš", address = "tomas@acme.test" }, new { name = (string?)null, address = "partner1@partner.test" } },
            bcc = new[] { new { name = (string?)null, address = "amara@acme.test" } },
            subject = "Kế hoạch quý I " + tag,
            html = "<p>Xin chào <b>mọi người</b></p>",
        });

        var first = await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 30 }));
        var undo = await Data(await api.PostAsync($"/api/v1/mail/outgoing/{first.GetProperty("outgoingId").GetGuid()}/cancel", null));
        undo.GetGuid().Should().Be(draftId, "undo gives the draft back to the compose window");

        var send = await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 30 }));
        (await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 30 })).StatusCode.Should().Be(HttpStatusCode.Conflict, "one pending send per draft");
        var outgoingId = send.GetProperty("outgoingId").GetGuid();

        // Two dispatchers race for the same due send.
        await MakeDue(outgoingId);
        await Task.WhenAll(Dispatcher.RunOnceAsync(default), Dispatcher.RunOnceAsync(default));
        var row = await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId));
        row.Status.Should().Be(OutgoingStatus.Submitted);
        var rfcId = row.RfcMessageId.Trim('<', '>');

        // A crash right after submitting: the row is claimed again after its lease and must not duplicate anything.
        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == outgoingId).ExecuteUpdateAsync(o => o
            .SetProperty(x => x.Status, OutgoingStatus.Submitting).SetProperty(x => x.ClaimedAt, DateTimeOffset.UtcNow.AddMinutes(-10))));
        await Dispatcher.RunOnceAsync(default);

        (await CountMessages("priya@acme.test", rfcId, SystemLabels.Sent)).Should().Be(1);
        (await CountMessages("tomas@acme.test", rfcId, SystemLabels.Inbox)).Should().Be(1, "internal recipients are delivered directly, once");
        (await CountMessages("amara@acme.test", rfcId, SystemLabels.Inbox)).Should().Be(1, "Bcc recipients get it too");
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().Where(m => m.OutgoingId == outgoingId).ToListAsync());
        queued.Should().ContainSingle();
        var rcpts = await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == queued[0].Id).ToListAsync());
        rcpts.Select(r => r.Rcpt).Should().Equal("partner1@partner.test");

        // What leaves for the Internet is DKIM-signed and has no Bcc header; the draft is gone.
        await using var scope = stack.ApiScope();
        var raw = new MemoryStream();
        await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(queued[0].TenantId, queued[0].BlobSha256, raw);
        var text = Encoding.UTF8.GetString(raw.ToArray());
        text.Should().StartWith("DKIM-Signature:").And.NotContain("amara@acme.test").And.Contain("Message-ID: <" + rfcId + ">");
        (await api.GetAsync($"/api/v1/mail/drafts/{draftId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Scheduled_send_waits_in_scheduled_and_cancel_returns_it_to_drafts()
    {
        using var api = await Client("joao@acme.test");
        var draftId = await SaveDraft(api, new { to = new[] { new { address = "x@partner.test" } }, subject = "Agendado", html = "<p>Olá</p>" });
        var at = DateTimeOffset.UtcNow.AddHours(3);
        var s = await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { scheduleAt = at }));
        s.GetProperty("scheduled").GetBoolean().Should().BeTrue();
        var draft = await Data(await api.GetAsync($"/api/v1/mail/drafts/{draftId}"));
        var messageId = draft.GetProperty("messageId").GetGuid();
        var labels = await Db(db => (from ml in db.MessageLabels.IgnoreQueryFilters() join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                     where ml.MessageId == messageId select l.SystemKey).ToListAsync());
        labels.Should().Contain(SystemLabels.Scheduled).And.NotContain(SystemLabels.Drafts);

        await Dispatcher.RunOnceAsync(default);
        (await Db(db => db.Outgoing.IgnoreQueryFilters().SingleAsync(o => o.DraftId == draftId))).Status.Should().Be(OutgoingStatus.Scheduled, "not due yet");

        await Data(await api.PostAsync($"/api/v1/mail/outgoing/{s.GetProperty("outgoingId").GetGuid()}/cancel", null));
        labels = await Db(db => (from ml in db.MessageLabels.IgnoreQueryFilters() join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                 where ml.MessageId == messageId select l.SystemKey).ToListAsync());
        labels.Should().Contain(SystemLabels.Drafts).And.NotContain(SystemLabels.Scheduled);
    }

    [Fact]
    public async Task Scheduled_mail_that_was_deleted_does_not_go_out()
    {
        // BUG-627: deleting a message in "Scheduled" gave it the Trash label only; it was still sent at its time.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("ngoc@bluemail.test");
        async Task<(Guid Draft, Guid Message, Guid Outgoing)> Schedule(string what)
        {
            var draftId = await SaveDraft(api, new { to = new[] { new { address = "tuan@bluemail.test" } }, subject = $"{what} {tag}", html = "<p>x</p>" });
            var sent = await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { scheduleAt = DateTimeOffset.UtcNow.AddHours(1) }));
            var message = (await Data(await api.GetAsync($"/api/v1/mail/drafts/{draftId}"))).GetProperty("messageId").GetGuid();
            return (draftId, message, sent.GetProperty("outgoingId").GetGuid());
        }

        var deleted = await Schedule("xoa");
        var kept = await Schedule("giu");
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "trash", messageIds = new[] { deleted.Message } })).EnsureSuccessStatusCode();
        await MakeDue(deleted.Outgoing);
        await MakeDue(kept.Outgoing);
        while (await Dispatcher.RunOnceAsync(default) > 0)
        {
        }

        Task<OutgoingStatus> Status(Guid id) => Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).Select(o => o.Status).SingleAsync());
        (await Status(deleted.Outgoing)).Should().Be(OutgoingStatus.Cancelled);
        (await Status(kept.Outgoing)).Should().Be(OutgoingStatus.Submitted);
        var labels = await Db(db => (from ml in db.MessageLabels.IgnoreQueryFilters() join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                     where ml.MessageId == deleted.Message select l.SystemKey).ToListAsync());
        labels.Should().Contain([SystemLabels.Trash, SystemLabels.Drafts]).And.NotContain(SystemLabels.Scheduled, "restored, it is a draft again");
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "deleteForever", messageIds = new[] { deleted.Message } })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Scheduled_mail_with_a_file_type_blocked_since_does_not_go_out()
    {
        // BUG-381: blocked file types were checked when the send was queued only: a file type the organisation blocked during the
        // week a mail waited for its time still went out, inside and to the Internet.
        using var api = await Client("ngoc@bluemail.test");
        using var admin = await Client("lan@bluemail.test");
        var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
        create.Headers.Add("Tus-Resumable", "1.0.0");
        create.Headers.Add("Upload-Length", "10");
        create.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String("bang.csv"u8.ToArray()));
        var uploadId = (await Data(await api.SendAsync(create))).GetProperty("id").GetGuid();
        var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/uploads/{uploadId:N}") { Content = new ByteArrayContent("0123456789"u8.ToArray()) };
        patch.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/offset+octet-stream");
        patch.Headers.Add("Tus-Resumable", "1.0.0");
        patch.Headers.Add("Upload-Offset", "0");
        (await api.SendAsync(patch)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var draftId = await SaveDraft(api, new
        {
            to = new[] { new { address = "tuan@bluemail.test" } }, subject = "Hẹn giờ có tệp", html = "<p>x</p>",
            attachments = new[] { new { kind = "upload", uploadId, fileName = "bang.csv", contentType = "text/csv", size = 10L } },
        });
        var id = (await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { scheduleAt = DateTimeOffset.UtcNow.AddHours(1) })))
            .GetProperty("outgoingId").GetGuid();
        (await admin.PutAsJsonAsync("/api/v1/admin/policies/blocked_extensions", new { value = new[] { ".csv" } })).EnsureSuccessStatusCode();
        try
        {
            await MakeDue(id);
            await Dispatcher.RunOnceAsync(default);
            var row = await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).Select(o => new { o.Status, o.Error }).SingleAsync());
            row.Status.Should().Be(OutgoingStatus.Failed);
            row.Error.Should().Be("attachment_type_blocked");
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/v1/admin/policies/blocked_extensions", new { value = (string?)null });
            await api.DeleteAsync($"/api/v1/mail/drafts/{draftId}");
        }
    }

    [Fact]
    public async Task Scheduled_mail_of_someone_turned_off_or_unlicensed_since_does_not_go_out()
    {
        // An employee who leaves must not keep sending through mail scheduled before (BlueID user.disabled, licence removed).
        using var api = await Client("joao@acme.test");
        var me = (await Data(await api.GetAsync("/api/v1/me"))).GetProperty("id").GetGuid();
        async Task<(OutgoingStatus, string?)> RunDueAsync(Guid id)
        {
            await MakeDue(id);
            await Dispatcher.RunOnceAsync(default);
            return await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).Select(o => new ValueTuple<OutgoingStatus, string?>(o.Status, o.Error)).SingleAsync());
        }

        var turnedOff = await SaveDraft(api, new { to = new[] { new { address = "x@partner.test" } }, subject = "Hẹn giờ 1", html = "<p>x</p>" });
        var unlicensed = await SaveDraft(api, new { to = new[] { new { address = "x@partner.test" } }, subject = "Hẹn giờ 2", html = "<p>x</p>" });
        var first = (await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{turnedOff}/send", new { scheduleAt = DateTimeOffset.UtcNow.AddHours(1) }))).GetProperty("outgoingId").GetGuid();
        var second = (await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{unlicensed}/send", new { scheduleAt = DateTimeOffset.UtcNow.AddHours(1) }))).GetProperty("outgoingId").GetGuid();
        try
        {
            await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == me).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, BlueMail.Domain.Identity.UserStatus.Suspended)));
            (await RunDueAsync(first)).Should().Be((OutgoingStatus.Failed, "account_disabled"));
            await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == me).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, BlueMail.Domain.Identity.UserStatus.Active)));
            var reopened = await Data(await api.GetAsync($"/api/v1/mail/drafts/{turnedOff}"));
            reopened.GetProperty("sendError").GetString().Should().NotBeNullOrWhiteSpace("opening the draft says why it did not go (BUG-112)")
                .And.NotContain("error.", "a translated sentence, not a key");
            (await Data(await api.GetAsync($"/api/v1/mail/drafts/{unlicensed}"))).GetProperty("sendError").ValueKind.Should().Be(JsonValueKind.Null);

            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == me).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, DateTimeOffset.UtcNow)));
            (await RunDueAsync(second)).Should().Be((OutgoingStatus.Failed, "mailbox_locked"));

            // Not left in Scheduled: back in Drafts, where sending again shows why.
            var messageId = await Db(db => db.Drafts.IgnoreQueryFilters().Where(d => d.Id == turnedOff).Select(d => d.MessageId!.Value).SingleAsync());
            var labels = await Db(db => (from ml in db.MessageLabels.IgnoreQueryFilters() join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                         where ml.MessageId == messageId select l.SystemKey).ToListAsync());
            labels.Should().Contain(SystemLabels.Drafts).And.NotContain(SystemLabels.Scheduled);
        }
        finally
        {
            await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == me).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, BlueMail.Domain.Identity.UserStatus.Active)));
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == me).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, (DateTimeOffset?)null)));
        }
    }

    [Fact]
    public async Task Sender_cannot_use_an_address_that_is_not_theirs()
    {
        using var api = await Client("david@acme.test");
        var draftId = await SaveDraft(api, new { from = "olivia@acme.test", to = new[] { new { address = "x@partner.test" } }, subject = "spoof", html = "x" });
        (await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_odd_answer_of_the_receiving_server_does_not_send_the_message_again()
    {
        // PostgreSQL cannot store U+0000: "250 ... \0" failed the save of "delivered", so the message went out again at every lease (BUG-488).
        await using var mx = new FakeMx { FinalText = "queued\0as\u0001odd" };
        var tag = Guid.NewGuid().ToString("N")[..8];
        mx.Rcpt[$"no-{tag}@partner.test"] = () => new SmtpReply(550, "5.1.1", "no\0body");
        var (msgId, _) = await QueueExternal("lucas@acme.test", $"yes-{tag}@partner.test", $"no-{tag}@partner.test");
        await Worker(mx, () => DateTimeOffset.UtcNow).RunOnceAsync(default);

        var rows = await Recipients(msgId);
        rows.Single(r => r.Rcpt.StartsWith("yes", StringComparison.Ordinal)).Should().Match<OutboundRecipient>(r =>
            r.Status == RecipientDeliveryStatus.Delivered && r.LastResponse == "250 2.0.0 queued as odd");
        rows.Single(r => r.Rcpt.StartsWith("no", StringComparison.Ordinal)).Should().Match<OutboundRecipient>(r =>
            r.Status == RecipientDeliveryStatus.Bounced && r.LastResponse == "550 5.1.1 no body");
    }

    [Fact]
    public async Task A_long_mta_sts_policy_does_not_stop_the_mail_to_its_domain()
    {
        // The policy is kept for the TLS report in 4000 characters: a longer one failed that insert, before each delivery (BUG-492).
        var domain = $"sts-{Guid.NewGuid().ToString("N")[..8]}.test";
        await using var mx = new FakeMx();
        await using var fakeDns = new FakeUdpDns();
        fakeDns.Mx[domain] = [((ushort)10, "mx." + domain)];
        fakeDns.A["mx." + domain] = [IPAddress.Loopback];
        var dns = new DnsClient(new DnsClientOptions { Servers = [fakeDns.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 1 });
        var sts = new MtaStsResolver(dns, new HttpClient());
        sts.Keep(domain, new StsPolicy(StsMode.Testing, [.. Enumerable.Range(0, StsPolicy.MaxMx).Select(i => $"mx{i}.{new string('a', 60)}.{domain}")], TimeSpan.FromDays(1), "1"));
        var scopes = stack.Api.Services.GetRequiredService<IServiceScopeFactory>();
        var options = new OutboundOptions { Helo = "out1.acme.test", SmtpPort = mx.Port, Dane = false, AllowPrivateMx = true };
        var (msgId, _) = await QueueExternal("lucas@acme.test", "x@" + domain);
        await new DeliveryWorker(scopes, new MxResolver(dns), sts, dns, options, new SendingIps(scopes, dns, options, NullLogger<SendingIps>.Instance),
            stack.Api.Services.GetRequiredService<Verp>(), new DnssecValidator(dns), NullLogger<DeliveryWorker>.Instance).RunOnceAsync(default);

        var row = (await Recipients(msgId)).Single();
        row.Status.Should().Be(RecipientDeliveryStatus.Delivered, row.LastResponse);
        (await Db(db => db.TlsResults.SingleAsync(t => t.PolicyDomain == domain))).PolicyString.Should().BeNull("too long to keep; the result counts all the same");
    }

    [Fact]
    public async Task A_delivery_that_fails_unexpectedly_counts_as_an_attempt_and_the_sender_is_told_in_the_end()
    {
        // BUG-494: the lease was left to expire each time: every 15 minutes for ever, 0 attempts, and no word to the sender.
        await using var mx = new FakeMx();
        var (msgId, rfcId) = await QueueExternal("lucas@acme.test", $"lost-{Guid.NewGuid().ToString("N")[..8]}@partner.test");
        var message = await Db(db => db.OutboundMessages.IgnoreQueryFilters().SingleAsync(m => m.Id == msgId));
        await stack.Api.Services.GetRequiredService<Amazon.S3.IAmazonS3>().DeleteObjectAsync(
            BlueMail.MailStore.BlobStore.Bucket, BlueMail.MailStore.BlobStore.ObjectKey(message.TenantId, message.BlobSha256));

        var now = DateTimeOffset.UtcNow;
        await Worker(mx, () => now).RunOnceAsync(default);
        var row = (await Recipients(msgId)).Single();
        (row.Status, row.Attempts, row.LockedUntil).Should().Be((RecipientDeliveryStatus.Deferred, 1, null));
        row.LastResponse.Should().StartWith("451 ");

        now = now.AddDays(5).AddMinutes(1);
        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId != msgId && (r.Status == RecipientDeliveryStatus.Queued || r.Status == RecipientDeliveryStatus.Deferred))
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, now.AddDays(1)))); // only this one
        await Worker(mx, () => now).RunOnceAsync(default);
        row = (await Recipients(msgId)).Single();
        row.Status.Should().Be(RecipientDeliveryStatus.Expired);
        row.DsnSentAt.Should().NotBeNull();
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "Delivery Status Notification (Failure)" && m.InReplyTo == rfcId)))
            .Should().Be(1, "told, though the message itself is gone");
    }

    [Fact]
    public async Task A_failure_notice_that_could_not_be_delivered_comes_later()
    {
        // BUG-497: the row said "sender told" before the notice was in the mailbox; when that failed, nobody ever learned of the bounce.
        await using var mx = new FakeMx();
        var rcpt = $"gone-{Guid.NewGuid().ToString("N")[..8]}@partner.test";
        mx.Rcpt[rcpt] = () => new SmtpReply(550, "5.1.1", "No such user");
        var (msgId, rfcId) = await QueueExternal("lucas@acme.test", rcpt);
        var user = await Db(db => db.OutboundMessages.IgnoreQueryFilters().Where(m => m.Id == msgId).Select(m => m.SenderUserId).SingleAsync());
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user && m.DeletedAt == null).Select(m => m.Id).SingleAsync());
        var tag = Guid.NewGuid().ToString("N")[..8];
        var now = DateTimeOffset.UtcNow;
        var worker = Worker(mx, () => now);
        Task<int> Notices() => Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "Delivery Status Notification (Failure)" && m.InReplyTo == rfcId));
        await using (await stack.RefuseWritesAsync(mailbox))
        {
            await worker.RunOnceAsync(default);
        }

        var row = (await Recipients(msgId)).Single();
        (row.Status, row.DsnSentAt).Should().Be((RecipientDeliveryStatus.Bounced, null));
        (await Notices()).Should().Be(0);

        now = now.AddMinutes(16); // past the lease
        await worker.SendOwedNoticesAsync(default);
        (await Notices()).Should().Be(1);
        row = (await Recipients(msgId)).Single();
        (row.DsnSentAt is not null, row.LockedUntil).Should().Be((true, null));
        now = now.AddMinutes(16);
        await worker.SendOwedNoticesAsync(default);
        (await Notices()).Should().Be(1, "told once");
        mx.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task An_outcome_the_database_refuses_is_stored_without_the_words_of_the_server()
    {
        // BUG-494: whatever is wrong with the stored words (BUG-488 was one case), "delivered" must not be lost: the message would go out again.
        var tag = "boom" + Guid.NewGuid().ToString("N")[..8];
        await using var mx = new FakeMx { FinalText = tag };
        var (msgId, _) = await QueueExternal("lucas@acme.test", $"{tag}@partner.test");
        await using var c = new Npgsql.NpgsqlConnection(stack.ConnectionString);
        await c.OpenAsync();
        async Task Sql(string sql)
        {
            await using var cmd = new Npgsql.NpgsqlCommand(sql, c);
            await cmd.ExecuteNonQueryAsync();
        }

        await Sql($"""
            CREATE FUNCTION mta.{tag}() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
            CREATE TRIGGER {tag} BEFORE UPDATE ON mta.outbound_recipients FOR EACH ROW WHEN (NEW.last_response LIKE '%{tag}%') EXECUTE FUNCTION mta.{tag}();
            """);
        try
        {
            await Worker(mx, () => DateTimeOffset.UtcNow).RunOnceAsync(default);
        }
        finally
        {
            await Sql($"DROP TRIGGER {tag} ON mta.outbound_recipients; DROP FUNCTION mta.{tag}();");
        }

        var row = (await Recipients(msgId)).Single();
        (row.Status, row.Attempts, row.LastResponse).Should().Be((RecipientDeliveryStatus.Delivered, 1, "250 2.0.0"));
    }

    [Fact]
    public async Task Large_outgoing_messages_wait_for_the_memory_budget()
    {
        // BUG-273: every domain of a large message read it in at once (32 in parallel), past the outbound container's memory.
        await using var mx = new FakeMx();
        var tag = Guid.NewGuid().ToString("N")[..8];
        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Status == RecipientDeliveryStatus.Queued)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddDays(1))));
        var (msgId, _) = await QueueExternalHtml("lucas@acme.test", "<p>" + new string('x', 1_200_000) + "</p>", $"big-{tag}@partner.test");
        var held = await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(long.MaxValue, default);
        Task<int> run;
        try
        {
            var now = DateTimeOffset.UtcNow;
            run = Worker(mx, () => now).RunOnceAsync(default);
            await Task.Delay(1500);
            run.IsCompleted.Should().BeFalse("the budget is held");
            mx.Received.Should().BeEmpty();
        }
        finally
        {
            held.Dispose();
        }

        await run.WaitAsync(TimeSpan.FromSeconds(60));
        (await Recipients(msgId)).Single().Status.Should().Be(RecipientDeliveryStatus.Delivered);
    }

    [Fact]
    public async Task A_domain_with_many_mx_hosts_gets_only_a_few_connections_and_none_to_private_addresses()
    {
        // BUG-309: every MX host and address of a stranger's domain was tried, each waiting for its connection time limit, and
        // MX hosts on private or loopback addresses were connected to.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var domain = $"many-{tag}.test";
        await using var fakeDns = new FakeUdpDns();
        fakeDns.Mx[domain] = [.. Enumerable.Range(0, 40).Select(i => ((ushort)10, $"mx{i}.{domain}"))];
        for (var i = 0; i < 40; i++)
        {
            fakeDns.A[$"mx{i}.{domain}"] = [IPAddress.Loopback];
        }

        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connections = 0;
        using var stop = new CancellationTokenSource();
        var accept = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var c = await listener.AcceptTcpClientAsync(stop.Token);
                    Interlocked.Increment(ref connections);
                    await c.GetStream().WriteAsync("421 4.3.2 Busy\r\n"u8.ToArray(), stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        });

        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Status == RecipientDeliveryStatus.Queued || r.Status == RecipientDeliveryStatus.Deferred)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddDays(1))));
        var (msgId, _) = await QueueExternal("lucas@acme.test", $"x@{domain}");
        var dns = new DnsClient(new DnsClientOptions { Servers = [fakeDns.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 1 });
        var scopes = stack.Api.Services.GetRequiredService<IServiceScopeFactory>();
        async Task RunAsync(bool allowPrivate)
        {
            var options = new OutboundOptions
            {
                Helo = "out1.acme.test", SmtpPort = ((IPEndPoint)listener.LocalEndpoint).Port, Dane = false, AllowPrivateMx = allowPrivate,
            };
            var worker = new DeliveryWorker(scopes, new MxResolver(dns), new MtaStsResolver(dns, new HttpClient()), dns, options,
                new SendingIps(scopes, dns, options, NullLogger<SendingIps>.Instance), stack.Api.Services.GetRequiredService<Verp>(), new DnssecValidator(dns),
                NullLogger<DeliveryWorker>.Instance);
            (await worker.RunOnceAsync(default)).Should().Be(1);
            await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == msgId)
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-1)).SetProperty(x => x.LockedUntil, (DateTimeOffset?)null)));
        }

        try
        {
            await RunAsync(allowPrivate: true);
            connections.Should().BeInRange(1, 5, "only the first few addresses are tried");
            (await Recipients(msgId)).Single().Status.Should().Be(RecipientDeliveryStatus.Deferred);

            Interlocked.Exchange(ref connections, 0);
            await RunAsync(allowPrivate: false);
            connections.Should().Be(0, "a loopback MX of a stranger's domain is not one to connect to");
            (await Recipients(msgId)).Single().LastResponse.Should().Contain("No reachable MX host");
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await accept;
            await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == msgId)
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddDays(30))));
        }
    }

    [Fact]
    public async Task A_silent_server_holds_neither_the_mail_nor_the_memory_of_the_others()
    {
        // The next pass waited for the slowest server of this one: one silent host stopped the mail of everyone for minutes.
        var tag = Guid.NewGuid().ToString("N")[..8];
        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Status == RecipientDeliveryStatus.Queued || r.Status == RecipientDeliveryStatus.Deferred)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddDays(1))));
        await using var mx = new FakeMx();
        using var silent = new System.Net.Sockets.TcpListener(IPAddress.Parse("127.0.0.2"), mx.Port); // takes connections and says nothing
        silent.Start();
        await using var fakeDns = new FakeUdpDns();
        fakeDns.A[$"slow-{tag}.test"] = [IPAddress.Parse("127.0.0.2")];
        fakeDns.A[$"fast-{tag}.test"] = [IPAddress.Loopback];
        var dns = new DnsClient(new DnsClientOptions { Servers = [fakeDns.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 1 });
        var scopes = stack.Api.Services.GetRequiredService<IServiceScopeFactory>();
        var now = DateTimeOffset.UtcNow;
        var options = new OutboundOptions { Helo = "out1.acme.test", SmtpPort = mx.Port, Dane = false, AllowPrivateMx = true, StopGrace = TimeSpan.Zero, Clock = () => now };
        var worker = new DeliveryWorker(scopes, new MxResolver(dns), new MtaStsResolver(dns, new HttpClient()), dns, options,
            new SendingIps(scopes, dns, options, NullLogger<SendingIps>.Instance), stack.Api.Services.GetRequiredService<Verp>(), new DnssecValidator(dns),
            NullLogger<DeliveryWorker>.Instance);
        var (slowId, _) = await QueueExternalHtml("lucas@acme.test", "<p>" + new string('x', 1_200_000) + "</p>", $"x@slow-{tag}.test");
        using var stop = new CancellationTokenSource();
        now = DateTimeOffset.UtcNow;
        var (slowCount, slow) = await worker.StartAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(30));
        try
        {
            slowCount.Should().Be(1);
            using var connected = await silent.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(20));
            BlueMail.Application.Scanning.MessageMemory.InUseMb.Should().Be(0, "a server that says nothing holds no memory of the others");

            var (fastId, _) = await QueueExternal("lucas@acme.test", $"x@fast-{tag}.test");
            now = DateTimeOffset.UtcNow;
            var (fastCount, fast) = await worker.StartAsync(default);
            fastCount.Should().Be(1);
            await fast.WaitAsync(TimeSpan.FromSeconds(30));
            (await Recipients(fastId)).Single().Status.Should().Be(RecipientDeliveryStatus.Delivered);

            now = now.AddMinutes(14);
            (await worker.StartAsync(default)).Count.Should().Be(0);
            now = now.AddMinutes(14);
            (await worker.StartAsync(default)).Count.Should().Be(0, "the lease of a delivery that still runs is renewed: no second worker sends it");
            slow.IsCompleted.Should().BeFalse();
        }
        finally
        {
            await stop.CancelAsync();
            await slow.ContinueWith(_ => { }, TaskScheduler.Default);
            await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == slowId)
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, RecipientDeliveryStatus.Cancelled).SetProperty(x => x.LockedUntil, (DateTimeOffset?)null)));
        }
    }

    /// <summary>One message is being handed over and a second waits for its turn: <paramref name="meanwhile"/>, then the first is finished.</summary>
    private async Task<(OutboundRecipient Waiting, int Received)> WhileOneWaitsAsync(Func<long, CancellationTokenSource, Task> meanwhile)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Status == RecipientDeliveryStatus.Queued || r.Status == RecipientDeliveryStatus.Deferred)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddDays(1))));
        await using var mx = new FakeMx { HoldFinalReply = new TaskCompletionSource() };
        using var stop = new CancellationTokenSource();
        using var worker = Worker(mx, () => DateTimeOffset.UtcNow, parallel: 1);
        await QueueExternal("lucas@acme.test", $"x@one-{tag}.test");
        var (_, first) = await worker.StartAsync(stop.Token);
        await mx.ContentArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var (id, _) = await QueueExternal("lucas@acme.test", $"x@two-{tag}.test");
        var (count, second) = await worker.StartAsync(stop.Token);
        count.Should().Be(1);
        var waiting = (await Recipients(id)).Single();
        waiting.LockedUntil.Should().NotBeNull("it is taken and waits for the first one's turn to end");

        await meanwhile(waiting.Id, stop);
        mx.HoldFinalReply.SetResult();
        await Task.WhenAll(first, second).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(30));
        return ((await Recipients(id)).Single(), mx.Received.Count);
    }

    [Fact]
    public async Task A_message_cancelled_while_it_waits_for_its_turn_is_not_sent()
    {
        // Behind slow servers a message waits here for a long time: it went out after the administrator had been told it was cancelled.
        using var admin = await Client("olivia@acme.test");
        var (row, received) = await WhileOneWaitsAsync(async (id, _) =>
            (await admin.PostAsJsonAsync("/api/v1/admin/queue/cancel", new { ids = new[] { id } })).EnsureSuccessStatusCode());
        (received, row.Status, row.Attempts).Should().Be((1, RecipientDeliveryStatus.Cancelled, 0));
    }

    [Fact]
    public async Task What_waits_for_its_turn_when_the_worker_stops_goes_out_at_once_after_the_restart()
    {
        // It was not begun, but stayed taken until its lease ended: a quarter of an hour's delay at every restart.
        var (row, received) = await WhileOneWaitsAsync((_, stop) => stop.CancelAsync());
        (received, row.Status, row.Attempts, row.LockedUntil).Should().Be((1, RecipientDeliveryStatus.Queued, 0, null));
    }

    [Fact]
    public async Task A_notice_that_waits_for_memory_does_not_hold_the_mail_of_the_others()
    {
        // Large messages on their way to slow servers have all the memory: the pass waited with the notice, and with it everyone's mail.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (largeId, rfc) = await QueueExternalHtml("lucas@acme.test", "<p>" + new string('x', 1_200_000) + "</p>", $"x@large-{tag}.test");
        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == largeId).ExecuteUpdateAsync(r => r
            .SetProperty(x => x.Status, RecipientDeliveryStatus.Bounced).SetProperty(x => x.LastResponse, "550 5.1.1 no").SetProperty(x => x.LockedUntil, DateTimeOffset.UtcNow.AddMinutes(-1))));
        var (smallId, _) = await QueueExternal("lucas@acme.test", $"x@small-{tag}.test");
        await using var mx = new FakeMx();
        using var worker = Worker(mx, () => DateTimeOffset.UtcNow);
        Task done;
        using (await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(long.MaxValue / 2, default))
        {
            (_, done) = await worker.StartAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
            for (var i = 0; i < 100 && (await Recipients(smallId)).Single().Status != RecipientDeliveryStatus.Delivered; i++)
            {
                await Task.Delay(100);
            }

            (await Recipients(smallId)).Single().Status.Should().Be(RecipientDeliveryStatus.Delivered);
            (await FailureNotices(rfc)).Should().Be(0);
        }

        await done.WaitAsync(TimeSpan.FromSeconds(30));
        (await FailureNotices(rfc)).Should().Be(1, "it comes when there is memory again");
    }

    /// <summary>A server that takes connections and says nothing, on another loopback address at the port of <paramref name="mx"/>.</summary>
    private static System.Net.Sockets.TcpListener Silent(FakeMx mx)
    {
        var silent = new System.Net.Sockets.TcpListener(IPAddress.Parse("127.0.0.2"), mx.Port);
        silent.Start(1000);
        return silent;
    }

    private DeliveryWorker DirectWorker(FakeUdpDns fakeDns, OutboundOptions options)
    {
        var dns = new DnsClient(new DnsClientOptions { Servers = [fakeDns.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 1 });
        var scopes = stack.Api.Services.GetRequiredService<IServiceScopeFactory>();
        return new DeliveryWorker(scopes, new MxResolver(dns), new MtaStsResolver(dns, new HttpClient()), dns, options,
            new SendingIps(scopes, dns, options, NullLogger<SendingIps>.Instance), stack.Api.Services.GetRequiredService<Verp>(), new DnssecValidator(dns),
            NullLogger<DeliveryWorker>.Instance);
    }

    private Task<int> NothingElseDueAsync() =>
        Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Status == RecipientDeliveryStatus.Queued || r.Status == RecipientDeliveryStatus.Deferred)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddDays(1))));

    [Fact]
    public async Task Silent_servers_do_not_take_every_turn()
    {
        // Every turn went to connections nobody answered on, for five minutes each: no other mail left.
        await NothingElseDueAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var mx = new FakeMx();
        using var silent = Silent(mx);
        await using var fakeDns = new FakeUdpDns();
        fakeDns.A[$"slow-{tag}.test"] = [IPAddress.Parse("127.0.0.2")];
        fakeDns.A[$"fast-{tag}.test"] = [IPAddress.Loopback];
        using var worker = DirectWorker(fakeDns, new OutboundOptions { Helo = "out1.acme.test", SmtpPort = mx.Port, Dane = false, AllowPrivateMx = true, StopGrace = TimeSpan.Zero,
            MaxParallelDomains = 1, SilentAfter = TimeSpan.FromSeconds(1) });
        using var stop = new CancellationTokenSource();
        var (slowId, _) = await QueueExternal("lucas@acme.test", $"x@slow-{tag}.test");
        var (_, slow) = await worker.StartAsync(stop.Token);
        try
        {
            using var connected = await silent.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(20));
            var (fastId, _) = await QueueExternal("lucas@acme.test", $"x@fast-{tag}.test");
            var (count, fast) = await worker.StartAsync(stop.Token);
            count.Should().Be(1);
            await fast.WaitAsync(TimeSpan.FromSeconds(15));
            (await Recipients(fastId)).Single().Status.Should().Be(RecipientDeliveryStatus.Delivered);
            slow.IsCompleted.Should().BeFalse();

            // It speaks at last: its message takes a turn again and goes out.
            await using var s = connected.GetStream();
            var r = new StreamReader(s, Encoding.ASCII);
            foreach (var line in new[] { "220 slow.test", "", "250 slow.test", "", "250 ok", "", "250 ok", "", "354 go", "DATA", "250 2.0.0 taken" })
            {
                if (line == "DATA")
                {
                    while (await r.ReadLineAsync() is { } l && l != ".")
                    {
                    }
                }
                else if (line.Length == 0)
                {
                    await r.ReadLineAsync();
                }
                else
                {
                    await s.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"));
                }
            }

            await slow.WaitAsync(TimeSpan.FromSeconds(20));
            (await Recipients(slowId)).Single().Status.Should().Be(RecipientDeliveryStatus.Delivered);
        }
        finally
        {
            await stop.CancelAsync();
            await slow.ContinueWith(_ => { }, TaskScheduler.Default);
            await LeaveNothingQueuedAsync($"x@slow-{tag}.test");
        }
    }

    [Fact]
    public async Task A_few_domains_with_much_mail_and_silent_servers_leave_room_for_the_others()
    {
        // A hundred messages of one domain were taken at once: those of ten such domains were all that is taken at a time.
        await NothingElseDueAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var mx = new FakeMx();
        using var silent = Silent(mx);
        await using var fakeDns = new FakeUdpDns();
        for (var d = 0; d < 10; d++)
        {
            fakeDns.A[$"d{d}-{tag}.test"] = [IPAddress.Parse("127.0.0.2")];
        }

        fakeDns.A[$"fast-{tag}.test"] = [IPAddress.Loopback];
        var (first, _) = await QueueExternal("lucas@acme.test", $"x@fast-{tag}.test");
        await stack.SqlAsync($"""
            WITH m AS (INSERT INTO mta.outbound_messages (id, tenant_id, sender_user_id, blob_sha256, size, envelope_from, dkim_domain, rfc_message_id, smtp_utf8, eight_bit, priority, is_notification, sender_locale, notify_success, created_at)
                SELECT gen_random_uuid(), tenant_id, sender_user_id, blob_sha256, size, envelope_from, dkim_domain, rfc_message_id, smtp_utf8, eight_bit, priority, is_notification, sender_locale, notify_success, created_at
                FROM mta.outbound_messages, generate_series(1, 1000) WHERE id = '{first}' RETURNING id, tenant_id),
            n AS (SELECT id, tenant_id, row_number() OVER () AS i FROM m)
            INSERT INTO mta.outbound_recipients (tenant_id, outbound_message_id, rcpt, domain, status, attempts, next_attempt_at)
            SELECT tenant_id, id, 'x@d' || i % 10 || '-{tag}.test', 'd' || i % 10 || '-{tag}.test', 'QUEUED', 0, now() - (i % 10 + 1) * interval '1 hour' FROM n
            """);
        using var worker = DirectWorker(fakeDns, new OutboundOptions { Helo = "out1.acme.test", SmtpPort = mx.Port, Dane = false, AllowPrivateMx = true, StopGrace = TimeSpan.Zero, SilentAfter = TimeSpan.FromSeconds(1) });
        using var stop = new CancellationTokenSource();
        var running = new List<Task>();
        try
        {
            for (var i = 0; i < 60 && (await Recipients(first)).Single().Status != RecipientDeliveryStatus.Delivered; i++)
            {
                var (count, done) = await worker.StartAsync(stop.Token);
                running.Add(done);
                await Task.Delay(count > 0 ? 10 : 500);
            }

            (await Recipients(first)).Single().Status.Should().Be(RecipientDeliveryStatus.Delivered);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(running).ContinueWith(_ => { }, TaskScheduler.Default);
            await stack.SqlAsync($"DELETE FROM mta.outbound_recipients WHERE domain LIKE 'd%-{tag}.test'");
        }
    }

    [Fact]
    public async Task A_message_too_large_for_the_memory_left_is_not_an_attempt_and_keeps_no_server_waiting()
    {
        // It waited with the connection open until the server hung up: an attempt that failed for nothing the server did, again and again.
        await NothingElseDueAsync();
        await using var mx = new FakeMx();
        var (id, _) = await QueueExternalHtml("lucas@acme.test", "<p>" + new string('x', 1_200_000) + "</p>", $"x@big-{Guid.NewGuid().ToString("N")[..8]}.test");
        var now = DateTimeOffset.UtcNow;
        using var worker = Worker(mx, () => now, patienceSeconds: 1);
        using (await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(long.MaxValue, default))
        {
            await worker.RunOnceAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        }

        var row = (await Recipients(id)).Single();
        (row.Status, row.Attempts, row.LockedUntil).Should().Be((RecipientDeliveryStatus.Queued, 0, null));
        now = now.AddMinutes(1);
        await worker.RunOnceAsync(default);
        (await Recipients(id)).Single().Status.Should().Be(RecipientDeliveryStatus.Delivered);
    }

    private Task<(Guid MessageId, string RfcId)> QueueExternal(string sender, params string[] rcpts) => QueueExternalHtml(sender, "<p>hi</p>", rcpts);

    private async Task<(Guid MessageId, string RfcId)> QueueExternalHtml(string sender, string html, params string[] rcpts)
    {
        using var api = await Client(sender);
        var draftId = await SaveDraft(api, new { to = rcpts.Select(r => new { address = r }).ToArray(), subject = "Ra ngoài " + Guid.NewGuid().ToString("N")[..6], html });
        var s = await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { }));
        var outgoingId = s.GetProperty("outgoingId").GetGuid();
        await MakeDue(outgoingId);
        await Dispatcher.RunOnceAsync(default);
        var m = await Db(db => db.OutboundMessages.IgnoreQueryFilters().SingleAsync(x => x.OutgoingId == outgoingId));
        return (m.Id, m.RfcMessageId!);
    }

    private DeliveryWorker Worker(FakeMx mx, Func<DateTimeOffset> clock, double stopGraceSeconds = 40, int parallel = 32, double patienceSeconds = 60)
    {
        var dns = new DnsClient(new DnsClientOptions { Servers = [new IPEndPoint(IPAddress.Loopback, 9)], Timeout = TimeSpan.FromMilliseconds(200), Attempts = 1 });
        var scopes = stack.Api.Services.GetRequiredService<IServiceScopeFactory>();
        var options = new OutboundOptions { Helo = "out1.acme.test", Smarthost = "127.0.0.1:" + mx.Port, Clock = clock, Lease = TimeSpan.FromMinutes(15),
            StopGrace = TimeSpan.FromSeconds(stopGraceSeconds), MaxParallelDomains = parallel, Patience = TimeSpan.FromSeconds(patienceSeconds) };
        return new DeliveryWorker(scopes, new MxResolver(dns), new MtaStsResolver(dns, new HttpClient()), dns, options,
            new SendingIps(scopes, dns, options, NullLogger<SendingIps>.Instance), stack.Api.Services.GetRequiredService<Verp>(), new DnssecValidator(dns),
            NullLogger<DeliveryWorker>.Instance);
    }

    private Task<List<OutboundRecipient>> Recipients(Guid messageId) =>
        Db(db => db.OutboundRecipients.IgnoreQueryFilters().AsNoTracking().Where(r => r.OutboundMessageId == messageId).OrderBy(r => r.Rcpt).ToListAsync());

    [Fact]
    public async Task A_failure_dsn_does_not_reach_a_sender_whose_mailbox_was_locked_since()
    {
        // BUG-110: a locked mailbox (mail licence gone, or erased: docs/00 D40) receives nothing, DSNs included.
        await using var mx = new FakeMx();
        var tag = Guid.NewGuid().ToString("N")[..8];
        mx.Rcpt[$"bad-{tag}@partner.test"] = () => new SmtpReply(550, "5.1.1", "No such user");
        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Status == RecipientDeliveryStatus.Queued)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddDays(1))));
        var (msgId, rfcId) = await QueueExternal("lucas@acme.test", $"bad-{tag}@partner.test");
        var sender = await Db(db => db.OutboundMessages.IgnoreQueryFilters().Where(m => m.Id == msgId).Select(m => m.SenderUserId!.Value).SingleAsync());
        await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sender).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, DateTimeOffset.UtcNow)));
        try
        {
            var now = DateTimeOffset.UtcNow;
            var worker = Worker(mx, () => now);
            while (await worker.RunOnceAsync(default) > 0)
            {
            }

            (await Recipients(msgId)).Single().Status.Should().Be(RecipientDeliveryStatus.Bounced);
            (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.InReplyTo == rfcId))).Should().Be(0);
        }
        finally
        {
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sender).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, (DateTimeOffset?)null)));
        }
    }

    [Fact]
    public async Task Delivery_per_recipient_outcomes_retry_schedule_suppression_and_dsn()
    {
        await using var mx = new FakeMx();
        var attemptsSlow = 0;
        mx.Rcpt["bad@partner.test"] = () => new SmtpReply(550, "5.1.1", "No such user");
        mx.Rcpt["slow@partner.test"] = () => Interlocked.Increment(ref attemptsSlow) == 1 ? new SmtpReply(451, "4.2.1", "Mailbox busy, try later") : null;
        // Mail other tests left in the queue (they only check what was queued) is not this worker's to deliver.
        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Status == RecipientDeliveryStatus.Queued)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddDays(1))));
        var (msgId, rfcId) = await QueueExternal("lucas@acme.test", "ok@partner.test", "bad@partner.test", "slow@partner.test");
        var now = DateTimeOffset.UtcNow; // after queueing: the rows are due "now" by the database clock
        var worker = Worker(mx, () => now);
        while (await worker.RunOnceAsync(default) > 0)
        {
        }

        var r = await Recipients(msgId);
        r.Single(x => x.Rcpt == "ok@partner.test").Status.Should().Be(RecipientDeliveryStatus.Delivered);
        var bad = r.Single(x => x.Rcpt == "bad@partner.test");
        bad.Status.Should().Be(RecipientDeliveryStatus.Bounced);
        bad.LastResponse.Should().Contain("5.1.1");
        var slow = r.Single(x => x.Rcpt == "slow@partner.test");
        slow.Status.Should().Be(RecipientDeliveryStatus.Deferred);
        slow.NextAttemptAt.Should().BeCloseTo(now + TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5));

        (await Db(db => db.Suppressions.AnyAsync(s => s.Address == "bad@partner.test"))).Should().BeTrue("hard bounces are suppressed");
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "Delivery Status Notification (Failure)" && m.InReplyTo == rfcId)))
            .Should().Be(1, "the sender gets one failure DSN for the bounced recipient");

        // The retry happens on schedule, not before.
        now += TimeSpan.FromMinutes(2);
        await worker.RunOnceAsync(default);
        (await Recipients(msgId)).Single(x => x.Rcpt == "slow@partner.test").Status.Should().Be(RecipientDeliveryStatus.Deferred);
        now += TimeSpan.FromMinutes(4);
        await worker.RunOnceAsync(default);
        (await Recipients(msgId)).Single(x => x.Rcpt == "slow@partner.test").Status.Should().Be(RecipientDeliveryStatus.Delivered);

        mx.Received.SelectMany(x => x.Rcpts).Should().BeEquivalentTo(["ok@partner.test", "slow@partner.test"], "each accepted recipient got it exactly once");
        Encoding.UTF8.GetString(mx.Received.First().Data).Should().StartWith("DKIM-Signature:");
    }

    [Fact]
    public async Task Temporary_failures_end_with_delay_notice_then_expiry_dsn()
    {
        await using var mx = new FakeMx();
        mx.Rcpt["never@partner.test"] = () => new SmtpReply(452, "4.2.2", "Over quota");
        var (msgId, rfcId) = await QueueExternal("sofia@acme.test", "never@partner.test");
        var now = DateTimeOffset.UtcNow;
        var worker = Worker(mx, () => now);
        await worker.RunOnceAsync(default);

        now += RetrySchedule.DelayNoticeAfter + TimeSpan.FromMinutes(1);
        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == msgId).ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, now.AddSeconds(-1))));
        await worker.RunOnceAsync(default);
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "Delivery Status Notification (Delay)" && m.InReplyTo == rfcId))).Should().Be(1);

        now += RetrySchedule.GiveUpAfter;
        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == msgId).ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, now.AddSeconds(-1))));
        await worker.RunOnceAsync(default);
        (await Recipients(msgId)).Single().Status.Should().Be(RecipientDeliveryStatus.Expired);
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "Delivery Status Notification (Failure)" && m.InReplyTo == rfcId))).Should().Be(1);
    }

    [Fact]
    public async Task A_message_on_its_way_when_the_worker_stops_is_finished_and_stored_as_delivered()
    {
        // The stop cut the wait for the reply, the QUIT or the storing of the outcome: after the lease the receiver got the message again.
        await using var mx = new FakeMx { HoldFinalReply = new TaskCompletionSource() };
        var (msgId, _) = await QueueExternal("fatima@acme.test", $"stop-{Guid.NewGuid().ToString("N")[..8]}@partner.test");
        using var stop = new CancellationTokenSource();
        var run = Worker(mx, () => DateTimeOffset.UtcNow).RunOnceAsync(stop.Token);
        await mx.ContentArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await stop.CancelAsync();
        await Task.Delay(500);
        mx.HoldFinalReply.SetResult();
        try
        {
            await run.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (OperationCanceledException)
        {
            // stopped
        }

        var row = (await Recipients(msgId)).Single();
        (row.Status, row.LockedUntil).Should().Be((RecipientDeliveryStatus.Delivered, null));
        mx.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task Worker_killed_before_the_final_reply_retries_after_the_lease_and_delivers_once()
    {
        await using var mx = new FakeMx();
        var (msgId, _) = await QueueExternal("fatima@acme.test", "kill@partner.test");
        var now = DateTimeOffset.UtcNow;
        var worker = Worker(mx, () => now, stopGraceSeconds: 0);

        mx.HoldFinalReply = new TaskCompletionSource();
        using (var kill = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            var act = () => worker.RunOnceAsync(kill.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        mx.Received.Should().BeEmpty("the receiver never acknowledged the message");
        var r = (await Recipients(msgId)).Single();
        r.Status.Should().Be(RecipientDeliveryStatus.Queued);
        r.LockedUntil.Should().NotBeNull("the lease of the killed worker is still there");

        // Another worker cannot take it while the lease holds; after it expires it can.
        mx.HoldFinalReply = null;
        var second = Worker(mx, () => now);
        (await second.RunOnceAsync(default)).Should().Be(0);
        now += TimeSpan.FromMinutes(16);
        (await second.RunOnceAsync(default)).Should().Be(1);
        (await Recipients(msgId)).Single().Status.Should().Be(RecipientDeliveryStatus.Delivered);
        mx.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task Default_message_font_wraps_the_body_when_chosen()
    {
        using var ivan = await Client("ivan@acme.test");
        using var jiwoo = await Client("jiwoo@acme.test");
        async Task<string> SendAndRead(string subject)
        {
            var d = await SaveDraft(ivan, new
            {
                to = new[] { new { address = "jiwoo@acme.test" } }, subject, html = "<p>Nội dung <b>đậm</b></p>", attachments = Array.Empty<object>(),
            });
            var s = await Data(await ivan.PostAsJsonAsync($"/api/v1/mail/drafts/{d}/send", new { }));
            await MakeDue(s.GetProperty("outgoingId").GetGuid());
            await Dispatcher.RunOnceAsync(default);
            var inbox = await Data(await jiwoo.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
            var id = inbox.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == subject).GetProperty("latestMessageId").GetGuid();
            // The "original" view: the message source (headers and the parts as sent).
            return (await Data(await jiwoo.GetAsync($"/api/v1/mail/messages/{id}/original"))).GetProperty("headers").GetString()!;
        }

        var tag = Guid.NewGuid().ToString("N")[..6];
        (await SendAndRead("Phông mặc định " + tag)).Should().NotContain("font-family:Georgia", "nothing is added for the defaults");

        (await ivan.PutAsJsonAsync("/api/v1/me/settings", new { composeFontFamily = "SERIF", composeFontSize = "LARGE" })).EnsureSuccessStatusCode();
        try
        {
            var raw = await SendAndRead("Phông có chân " + tag);
            // Quoted-printable may fold the line; compare without soft line breaks.
            var flat = raw.Replace("=\r\n", "", StringComparison.Ordinal).Replace("=3D", "=", StringComparison.Ordinal);
            flat.Should().Contain("<div style=\"font-family:Georgia, 'Times New Roman', 'Noto Serif', serif;font-size:18px;\">");
        }
        finally
        {
            (await ivan.PutAsJsonAsync("/api/v1/me/settings", new { composeFontFamily = "DEFAULT", composeFontSize = "DEFAULT" })).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Reply_reply_all_and_forward_prefill_and_thread_together()
    {
        // ivan writes to jiwoo, cc david; jiwoo replies all; the reply joins the same conversation for ivan.
        using var ivan = await Client("ivan@acme.test");
        var d = await SaveDraft(ivan, new
        {
            to = new[] { new { address = "jiwoo@acme.test" } }, cc = new[] { new { address = "david@acme.test" } },
            subject = "Kế hoạch tuần", html = "<p>Gửi kế hoạch</p>",
            attachments = Array.Empty<object>(),
        });
        var s = await Data(await ivan.PostAsJsonAsync($"/api/v1/mail/drafts/{d}/send", new { }));
        await MakeDue(s.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        using var jiwoo = await Client("jiwoo@acme.test");
        var inbox = await Data(await jiwoo.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var conv = inbox.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == "Kế hoạch tuần");
        var original = conv.GetProperty("latestMessageId").GetGuid();

        var all = await Data(await jiwoo.GetAsync($"/api/v1/mail/compose/from-message/{original}?mode=replyAll"));
        all.GetProperty("subject").GetString().Should().Be("Re: Kế hoạch tuần");
        all.GetProperty("to").EnumerateArray().Select(a => a.GetProperty("address").GetString()).Should().Equal("ivan@acme.test");
        all.GetProperty("cc").EnumerateArray().Select(a => a.GetProperty("address").GetString()).Should().Equal("david@acme.test");
        all.GetProperty("inReplyTo").GetString().Should().NotBeNullOrEmpty();
        all.GetProperty("html").GetString().Should().Contain("<blockquote").And.Contain("Gửi kế hoạch");

        var fwd = await Data(await jiwoo.GetAsync($"/api/v1/mail/compose/from-message/{original}?mode=forward"));
        fwd.GetProperty("subject").GetString().Should().Be("Fwd: Kế hoạch tuần");
        fwd.GetProperty("to").GetArrayLength().Should().Be(0);

        // Send the reply all and check that ivan sees one conversation with both messages.
        var replyDraft = await Data(await jiwoo.PostAsJsonAsync("/api/v1/mail/drafts", new { state = all }));
        var rs = await Data(await jiwoo.PostAsJsonAsync($"/api/v1/mail/drafts/{replyDraft.GetProperty("id").GetGuid()}/send", new { }));
        await MakeDue(rs.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);
        var ivanList = await Data(await ivan.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var thread = ivanList.GetProperty("items").EnumerateArray().Where(c => c.GetProperty("subject").GetString()!.EndsWith("Kế hoạch tuần", StringComparison.Ordinal)).ToList();
        thread.Should().ContainSingle("the reply joins the conversation (References/In-Reply-To)");
        thread[0].GetProperty("messageCount").GetInt32().Should().Be(2, "ivan's sent copy and jiwoo's reply");

        // "Delete this message": only jiwoo's reply goes to Trash, ivan's own message stays in the conversation.
        var full = await Data(await ivan.GetAsync($"/api/v1/mail/threads/{thread[0].GetProperty("threadId").GetGuid()}"));
        var replyId = full.GetProperty("messages").EnumerateArray().Last().GetProperty("message").GetProperty("id").GetGuid();
        (await ivan.PostAsJsonAsync("/api/v1/mail/actions", new { action = "trash", messageIds = new[] { replyId } })).EnsureSuccessStatusCode();
        var after = (await Data(await ivan.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
            .Where(c => c.GetProperty("subject").GetString()!.EndsWith("Kế hoạch tuần", StringComparison.Ordinal)).ToList();
        after.Should().ContainSingle().Which.GetProperty("messageCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Meeting_invitation_card_answer_goes_to_the_organizer_as_an_imip_reply()
    {
        // ivan (organizer) invites jiwoo, the way Outlook sends it: text/plain + text/calendar; method=REQUEST.
        var uid = "inv-" + Guid.NewGuid().ToString("N");
        var ics = string.Join("\r\n", "BEGIN:VCALENDAR", "METHOD:REQUEST", "VERSION:2.0", "BEGIN:VEVENT",
            "ORGANIZER;CN=Ivan:mailto:ivan@acme.test", "ATTENDEE;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:jiwoo@acme.test",
            "UID:" + uid, "SUMMARY:Họp tiến độ dự án", "DTSTART:20261126T020000Z", "DTEND:20261126T030000Z", "SEQUENCE:2",
            "END:VEVENT", "END:VCALENDAR", "");
        var invite = new BlueMail.Mime.MessageBuilder
        {
            From = new BlueMail.Mime.MailboxAddress("Ivan", "ivan@acme.test"), To = [new BlueMail.Mime.MailboxAddress(null, "jiwoo@acme.test")],
            Subject = "Họp tiến độ dự án", MessageId = uid + "@acme.test", TextBody = "Mời họp", Calendar = ("REQUEST", ics),
        }.ToBytes();
        await Db(async db =>
        {
            var u = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == "jiwoo@acme.test");
            var mb = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == u.Id).Select(m => m.Id).SingleAsync();
            await using var scope = stack.ApiScope();
            await OutgoingDispatcher.DeliverRawAsync(scope.ServiceProvider.GetRequiredService<PgMailStore>(), u.TenantId, invite,
                new MailboxDelivery(mb, [SystemLabels.Inbox]), default);
            return true;
        });

        using var jiwoo = await Client("jiwoo@acme.test");
        var list = await Data(await jiwoo.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var messageId = list.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == "Họp tiến độ dự án").GetProperty("latestMessageId").GetGuid();

        var card = await Data(await jiwoo.GetAsync($"/api/v1/mail/messages/{messageId}/invite"));
        card.GetProperty("method").GetString().Should().Be("REQUEST");
        card.GetProperty("canRespond").GetBoolean().Should().BeTrue();
        card.GetProperty("myResponse").ValueKind.Should().Be(JsonValueKind.Null);
        card.GetProperty("start").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 11, 26, 2, 0, 0, TimeSpan.Zero));

        (await jiwoo.PostAsJsonAsync($"/api/v1/mail/messages/{messageId}/invite/respond", new { response = "MAYBE" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var answered = await Data(await jiwoo.PostAsJsonAsync($"/api/v1/mail/messages/{messageId}/invite/respond", new { response = "ACCEPTED" }));
        answered.GetProperty("myResponse").GetString().Should().Be("ACCEPTED");
        (await Data(await jiwoo.GetAsync($"/api/v1/mail/messages/{messageId}/invite"))).GetProperty("myResponse").GetString().Should().Be("ACCEPTED");
        // Changing the answer keeps one row.
        await Data(await jiwoo.PostAsJsonAsync($"/api/v1/mail/messages/{messageId}/invite/respond", new { response = "DECLINED", sendReply = false }));
        (await Db(db => db.InviteResponses.IgnoreQueryFilters().CountAsync(r => r.Uid == uid))).Should().Be(1);

        // ivan gets the REPLY: subject per the answer, an iTIP REPLY with jiwoo's PARTSTAT, threaded to the invitation.
        using var ivan = await Client("ivan@acme.test");
        var ivanList = await Data(await ivan.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var reply = ivanList.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString()!.EndsWith("Họp tiến độ dự án", StringComparison.Ordinal)
            && c.GetProperty("subject").GetString() != "Họp tiến độ dự án");
        reply.GetProperty("subject").GetString().Should().Be("Accepted: Họp tiến độ dự án");
        var ivanCard = await Data(await ivan.GetAsync($"/api/v1/mail/messages/{reply.GetProperty("latestMessageId").GetGuid()}/invite"));
        ivanCard.GetProperty("method").GetString().Should().Be("REPLY");
        ivanCard.GetProperty("iAmOrganizer").GetBoolean().Should().BeTrue();
        ivanCard.GetProperty("canRespond").GetBoolean().Should().BeFalse();
        ivanCard.GetProperty("attendees").EnumerateArray().Should().ContainSingle().Which.GetProperty("response").GetString().Should().Be("ACCEPTED");
        (await CountMessages("jiwoo@acme.test", (await Db(db => db.Messages.IgnoreQueryFilters()
            .Where(m => m.Subject == "Accepted: Họp tiến độ dự án").Select(m => m.RfcMessageId).FirstAsync()))!, SystemLabels.Sent)).Should().Be(1, "a copy in Sent");

        // An invitation attached as an .ics file (no text/calendar alternative) gets the card too.
        var attached = new BlueMail.Mime.MessageBuilder
        {
            From = new BlueMail.Mime.MailboxAddress("Ivan", "ivan@acme.test"), To = [new BlueMail.Mime.MailboxAddress(null, "jiwoo@acme.test")],
            Subject = "Lời mời tệp ics", MessageId = uid + ".2@acme.test", TextBody = "Xem tệp đính kèm",
            Attachments = [new BlueMail.Mime.BuilderAttachment { FileName = "invite.ics", ContentType = "application/octet-stream",
                Open = () => new MemoryStream(Encoding.UTF8.GetBytes(ics.Replace(uid, uid + "-2", StringComparison.Ordinal))) }],
        }.ToBytes();
        await Db(async db =>
        {
            var u = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == "jiwoo@acme.test");
            var mb = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == u.Id).Select(m => m.Id).SingleAsync();
            await using var scope = stack.ApiScope();
            await OutgoingDispatcher.DeliverRawAsync(scope.ServiceProvider.GetRequiredService<PgMailStore>(), u.TenantId, attached,
                new MailboxDelivery(mb, [SystemLabels.Inbox]), default);
            return true;
        });
        var list2 = await Data(await jiwoo.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var attachedId = list2.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == "Lời mời tệp ics").GetProperty("latestMessageId").GetGuid();
        (await Data(await jiwoo.GetAsync($"/api/v1/mail/messages/{attachedId}/invite"))).GetProperty("uid").GetString().Should().Be(uid + "-2");

        // A message without an invitation has no card; another user cannot read jiwoo's.
        using var david = await Client("david@acme.test");
        (await david.GetAsync($"/api/v1/mail/messages/{messageId}/invite")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_read_receipt_that_could_not_be_sent_is_not_marked_sent()
    {
        // BUG-561: marked first, then sent: when the sending failed (or the browser was closed) it was never sent, and asking again said "already".
        var id = Guid.NewGuid().ToString("N")[..10];
        var mime = $"From: Priya <priya@acme.test>\r\nTo: tomas@acme.test\r\nSubject: Once more {id}\r\nMessage-ID: <{id}@acme.test>\r\n" +
                   "Disposition-Notification-To: <priya@acme.test>\r\nDate: Mon, 14 Dec 2026 09:00:00 +0700\r\n\r\nx\r\n";
        var boxes = await Db(db => db.Mailboxes.IgnoreQueryFilters().Join(db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "tomas@acme.test" || u.PrimaryEmail == "priya@acme.test"),
            m => m.OwnerId, u => u.Id, (m, u) => new { u.PrimaryEmail, m.Id, m.TenantId }).ToDictionaryAsync(x => x.PrimaryEmail));
        Guid messageId;
        await using (var scope = stack.ApiScope())
        {
            messageId = await OutgoingDispatcher.DeliverRawAsync(scope.ServiceProvider.GetRequiredService<PgMailStore>(), boxes["tomas@acme.test"].TenantId, Encoding.UTF8.GetBytes(mime),
                new MailboxDelivery(boxes["tomas@acme.test"].Id, [SystemLabels.Inbox]), default);
        }

        using var tomas = await Client("tomas@acme.test");
        Task<HttpResponseMessage> Answer() => tomas.PostAsJsonAsync($"/api/v1/mail/messages/{messageId}/read-receipt", new { send = true });
        await using (await stack.RefuseWritesAsync(boxes["priya@acme.test"].Id))
        {
            (await Answer()).IsSuccessStatusCode.Should().BeFalse();
        }

        (await Data(await Answer())).GetProperty("outcome").GetString().Should().Be("SENT");
        (await Data(await Answer())).GetProperty("outcome").GetString().Should().Be("ALREADY");
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == boxes["priya@acme.test"].Id && m.InReplyTo == id + "@acme.test"))).Should().Be(1);
    }

    [Fact]
    public async Task A_read_receipt_repeats_the_original_recipient_the_mx_recorded()
    {
        // As the MX stores it after ORCPT (RFC 8098 2.3): the receipt copies the field (3.2.3).
        var id = Guid.NewGuid().ToString("N")[..10];
        var mime = $"Original-Recipient: rfc822;ban-giam-doc@acme.test\r\nFrom: Priya <priya@acme.test>\r\nTo: tomas@acme.test\r\nSubject: Duyệt {id}\r\n" +
                   $"Message-ID: <{id}@acme.test>\r\nDisposition-Notification-To: <priya@acme.test>\r\nDate: Mon, 14 Dec 2026 09:00:00 +0700\r\nMIME-Version: 1.0\r\n" +
                   "Content-Type: text/plain; charset=utf-8\r\n\r\nXem giúp\r\n";
        var messageId = await Db(async db =>
        {
            var u = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == "tomas@acme.test");
            var mb = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == u.Id).Select(m => m.Id).SingleAsync();
            await using var scope = stack.ApiScope();
            await OutgoingDispatcher.DeliverRawAsync(scope.ServiceProvider.GetRequiredService<PgMailStore>(), u.TenantId, Encoding.UTF8.GetBytes(mime),
                new MailboxDelivery(mb, [SystemLabels.Inbox]), default);
            return await db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == mb && m.RfcMessageId == id + "@acme.test").Select(m => m.Id).SingleAsync();
        });

        using var tomas = await Client("tomas@acme.test");
        (await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/messages/{messageId}/read-receipt", new { send = true }))).GetProperty("outcome").GetString().Should().Be("SENT");
        var receipt = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                      join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                      join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                      where u.PrimaryEmail == "priya@acme.test" && m.InReplyTo == id + "@acme.test"
                                      select m).AsNoTracking().SingleAsync());
        await using var read = stack.ApiScope();
        var bytes = new MemoryStream();
        await read.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(receipt.TenantId, receipt.BlobSha256, bytes);
        var text = Encoding.UTF8.GetString(bytes.ToArray());
        text.Should().Contain("Original-Recipient: rfc822;ban-giam-doc@acme.test\r\nFinal-Recipient: rfc822;tomas@acme.test");
    }

    [Fact]
    public async Task High_importance_with_a_read_receipt_request_and_one_receipt_back()
    {
        using var priya = await Client("priya@acme.test");
        var subject = "Cần duyệt gấp " + Guid.NewGuid().ToString("N")[..8];
        var draftId = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)null, address = "tomas@acme.test" } },
            subject,
            html = "<p>Anh xem giúp em</p>",
            importance = "HIGH",
            readReceipt = true,
        });
        var draft = await Data(await priya.GetAsync($"/api/v1/mail/drafts/{draftId}"));
        draft.GetProperty("state").GetProperty("importance").GetString().Should().Be("high");

        var send = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }));
        await MakeDue(send.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        // tomas sees "!" in the list and the request on the message.
        using var tomas = await Client("tomas@acme.test");
        var list = await Data(await tomas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var conv = list.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == subject);
        conv.GetProperty("priority").GetInt16().Should().Be(MessagePriority.High);
        var thread = await Data(await tomas.GetAsync($"/api/v1/mail/threads/{conv.GetProperty("threadId").GetGuid()}"));
        var msg = thread.GetProperty("messages")[0].GetProperty("message");
        msg.GetProperty("readReceiptTo").GetString().Should().Be("priya@acme.test");
        msg.GetProperty("readReceiptSent").GetBoolean().Should().BeFalse();
        var messageId = msg.GetProperty("id").GetGuid();

        // The raw message has one MIME-Version (BUG-088) and Outlook's importance headers.
        var raw = await Db(db => db.Messages.IgnoreQueryFilters().AsNoTracking().FirstAsync(m => m.Id == messageId));
        await using (var scope = stack.ApiScope())
        {
            var bytes = new MemoryStream();
            await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(raw.TenantId, raw.BlobSha256, bytes);
            var parsed = BlueMail.Mime.MimeMessage.Parse(bytes.ToArray());
            parsed.Headers.All("MIME-Version").Should().ContainSingle();
            parsed.Headers.Text("Importance").Should().Be("high");
            parsed.Headers.Text("X-Priority").Should().Be("1 (Highest)");
            parsed.Headers.Text("Disposition-Notification-To").Should().Be("<priya@acme.test>");
        }

        // Sent without asking only to a From that is proven: here it came from inside. As if it had come over the MX without DMARC,
        // the automatic receipt is refused and nothing is claimed (BUG-199).
        await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == messageId).ExecuteUpdateAsync(m => m.SetProperty(x => x.AuthResults, "{\"dmarc\":\"none\"}")));
        var automatic = await tomas.PostAsJsonAsync($"/api/v1/mail/messages/{messageId}/read-receipt", new { send = true, automatic = true });
        automatic.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await automatic.Content.ReadAsStringAsync()).Should().Contain("read_receipt_ask");
        await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == messageId).ExecuteUpdateAsync(m => m.SetProperty(x => x.AuthResults, (string?)null)));

        // Two clicks at once (two windows): one receipt.
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            tomas.PostAsJsonAsync($"/api/v1/mail/messages/{messageId}/read-receipt", new { send = true })));
        var outcomes = new List<string>();
        foreach (var a in answers)
        {
            outcomes.Add((await Data(a)).GetProperty("outcome").GetString()!);
        }

        outcomes.Count(o => o == "SENT").Should().Be(1);
        outcomes.Count(o => o == "ALREADY").Should().Be(3);
        (await Data(await tomas.GetAsync($"/api/v1/mail/threads/{conv.GetProperty("threadId").GetGuid()}")))
            .GetProperty("messages")[0].GetProperty("message").GetProperty("readReceiptSent").GetBoolean().Should().BeTrue();

        // priya gets one disposition report, threaded to her message; it asks for nothing itself.
        var receipts = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                       join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                       join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                       where u.PrimaryEmail == "priya@acme.test" && m.InReplyTo == raw.RfcMessageId && m.ExpungedAt == null
                                       select m).AsNoTracking().ToListAsync());
        receipts.Should().ContainSingle();
        receipts[0].Subject.Should().EndWith(": " + subject); // "Read: …" / "Đã đọc: …" in tomas's language
        receipts[0].MdnTo.Should().BeNull();

        // Declining a second request only marks it; a message that asks nothing is refused; Spam never confirms.
        (await tomas.PostAsJsonAsync($"/api/v1/mail/messages/{receipts[0].Id}/read-receipt", new { send = true })).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "priya's receipt is not in tomas's mailbox");
        using var amara = await Client("amara@acme.test");
        var plain = await SaveDraft(priya, new { to = new[] { new { name = (string?)null, address = "amara@acme.test" } }, subject = subject + " (2)", html = "<p>x</p>", readReceipt = true });
        await MakeDue((await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{plain}/send", new { undoSeconds = 5 }))).GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);
        var amaraList = await Data(await amara.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var second = amaraList.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == subject + " (2)");
        second.GetProperty("priority").GetInt16().Should().Be(MessagePriority.Normal);
        var secondId = second.GetProperty("latestMessageId").GetGuid();
        (await Data(await amara.PostAsJsonAsync("/api/v1/mail/actions", new { action = "spam", messageIds = new[] { secondId } }))).ValueKind.Should().NotBe(JsonValueKind.Null);
        (await amara.PostAsJsonAsync($"/api/v1/mail/messages/{secondId}/read-receipt", new { send = true })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Data(await amara.PostAsJsonAsync($"/api/v1/mail/messages/{secondId}/read-receipt", new { send = false }))).GetProperty("outcome").GetString().Should().Be("DECLINED");
        (await Data(await amara.PostAsJsonAsync($"/api/v1/mail/messages/{secondId}/read-receipt", new { send = true }))).GetProperty("outcome").GetString().Should().Be("ALREADY");
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject!.EndsWith(": " + subject + " (2)")))).Should().Be(0, "declined: nothing sent");
    }

    /// <summary>
    /// BUG-412: a draft of the shared mailbox queued by a full member, who then keeps only "send as": the dispatcher could not touch the
    /// mailbox's draft, threw an access error that is not a send problem, and retried the row after every lease for ever.
    /// </summary>
    [Fact]
    public async Task A_queued_send_of_a_member_who_lost_access_fails_instead_of_retrying_for_ever()
    {
        using var olivia = await Client("olivia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var address = $"queue-{tag}@acme.test";
        var sid = await stack.AddResourceAccountAsync((await Data(await olivia.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid(), "SHARED_MAILBOX", address, "Queue");
        var tomasId = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "tomas@acme.test").Select(u => u.Id).SingleAsync());
        (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = tomasId, canRead = true, canSendAs = true, canSendOnBehalf = false }))
            .EnsureSuccessStatusCode();

        using var tomas = await Client("tomas@acme.test");
        var sharedId = (await Data(await tomas.GetAsync("/api/v1/mail/mailboxes"))).EnumerateArray().Single(b => b.GetProperty("email").GetString() == address).GetProperty("id").GetGuid();
        var d = await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/drafts?mailboxId={sharedId}", new
        {
            state = new { from = address, to = new[] { new { address = "amara@acme.test" } }, subject = "Queued " + tag, html = "<p>x</p>", attachments = Array.Empty<object>() },
        }));
        var s = await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/drafts/{d.GetProperty("id").GetGuid()}/send?mailboxId={sharedId}",
            new { scheduleAt = DateTimeOffset.UtcNow.AddHours(1) }));
        var outgoingId = s.GetProperty("outgoingId").GetGuid();

        (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = tomasId, canRead = false, canSendAs = true, canSendOnBehalf = false }))
            .EnsureSuccessStatusCode();
        await MakeDue(outgoingId);
        try
        {
            await Dispatcher.RunOnceAsync(default);
        }
        catch (BlueMail.MailStore.MailboxAccessDeniedException)
        {
            // what the old dispatcher let out: the row stays SUBMITTING and comes back after the lease
        }

        var row = await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId));
        row.Status.Should().Be(OutgoingStatus.Failed, "the sender is told instead of a retry after every lease");
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "Queued " + tag && m.MailboxId != sharedId))).Should().Be(0, "nothing went out");
    }

    [Fact]
    public async Task A_send_that_never_gets_through_stops_and_goes_back_to_drafts()
    {
        // BUG-496: an error that lasts brought the row back after every lease for ever; its sender only saw it being sent.
        using var tomas = await Client("tomas@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var ids = new List<Guid>();
        foreach (var n in new[] { "last", "over" })
        {
            var d = await Data(await tomas.PostAsJsonAsync("/api/v1/mail/drafts", new
            {
                state = new { from = "tomas@acme.test", to = new[] { new { address = "amara@acme.test" } }, subject = n + tag, html = "<p>x</p>", attachments = Array.Empty<object>() },
            }));
            var s = await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/drafts/{d.GetProperty("id").GetGuid()}/send", new { scheduleAt = DateTimeOffset.UtcNow.AddHours(1) }));
            ids.Add(s.GetProperty("outgoingId").GetGuid());
            var tries = OutgoingDispatcher.MaxAttempts - (n == "last" ? 1 : 0);
            var id = ids[^1];
            await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).ExecuteUpdateAsync(o => o.SetProperty(x => x.Attempts, tries)));
            await MakeDue(id);
        }

        await Dispatcher.RunOnceAsync(default);
        async Task<Outgoing> Row(Guid id) => await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == id));
        (await Row(ids[0])).Status.Should().Be(OutgoingStatus.Submitted, "one more try is allowed");
        var over = await Row(ids[1]);
        (over.Status, over.Error).Should().Be((OutgoingStatus.Failed, "send_failed"));
        var draft = await Db(db => db.Drafts.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == over.DraftId));
        var labels = await Db(db => db.MessageLabels.IgnoreQueryFilters().Where(l => l.MessageId == draft.MessageId)
            .Join(db.Labels.IgnoreQueryFilters(), l => l.LabelId, l => l.Id, (_, l) => l.SystemKey).ToListAsync());
        labels.Should().Contain(BlueMail.Domain.Mail.SystemLabels.Drafts).And.NotContain(BlueMail.Domain.Mail.SystemLabels.Scheduled);
    }

    [Fact]
    public async Task Answers_to_a_shared_mailbox_one_may_send_as_go_there()
    {
        // BUG-685: its address counted as the reader's own: an answer to a colleague writing as the shared mailbox was addressed to the
        // reader, and "reply all" left the shared mailbox out.
        using var olivia = await Client("olivia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var desk = $"desk-{tag}@acme.test";
        var sid = await stack.AddResourceAccountAsync((await Data(await olivia.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid(), "SHARED_MAILBOX", desk, "Desk");
        foreach (var member in new[] { "tomas@acme.test", "amara@acme.test" })
        {
            var id = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == member).Select(u => u.Id).SingleAsync());
            (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = id, canRead = true, canSendAs = true, canSendOnBehalf = false }))
                .EnsureSuccessStatusCode();
        }

        using var tomas = await Client("tomas@acme.test");
        using var amara = await Client("amara@acme.test");
        using var jiwoo = await Client("jiwoo@acme.test");
        async Task Send(HttpClient who, string? from, string subject, string to, string? cc = null)
        {
            var d = await SaveDraft(who, new
            {
                from, to = new[] { new { address = to } }, cc = cc is null ? [] : new[] { new { address = cc } }, subject, html = "<p>Hello</p>", attachments = Array.Empty<object>(), readReceipt = from is not null,
            });
            var s = await Data(await who.PostAsJsonAsync($"/api/v1/mail/drafts/{d}/send", new { }));
            await MakeDue(s.GetProperty("outgoingId").GetGuid());
            await Dispatcher.RunOnceAsync(default);
        }

        async Task<(string From, string To, string Cc)> Answer(HttpClient who, string subject, string mode)
        {
            var id = (await Data(await who.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
                .First(c => c.GetProperty("subject").GetString() == subject).GetProperty("latestMessageId").GetGuid();
            var state = await Data(await who.GetAsync($"/api/v1/mail/compose/from-message/{id}?mode={mode}"));
            string List(string name) => string.Join(",", state.GetProperty(name).EnumerateArray().Select(a => a.GetProperty("address").GetString()));
            return (state.GetProperty("from").GetString()!, List("to"), List("cc"));
        }

        await Send(amara, desk, "From the desk " + tag, "tomas@acme.test");
        (await Answer(tomas, "From the desk " + tag, "reply")).Should().Be(("tomas@acme.test", desk, ""));

        // BUG-687: the receipt the colleague asked for there was refused as one's own request.
        var asked = (await Data(await tomas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
            .First(c => c.GetProperty("subject").GetString() == "From the desk " + tag).GetProperty("latestMessageId").GetGuid();
        (await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/messages/{asked}/read-receipt", new { send = true }))).GetProperty("outcome").GetString().Should().Be("SENT");

        await Send(jiwoo, null, "To both " + tag, "tomas@acme.test", desk);
        (await Answer(tomas, "To both " + tag, "replyAll")).Should().Be(("tomas@acme.test", "jiwoo@acme.test", desk));

        // What one sent as the shared mailbox goes on to the same people, from the same address.
        (await Answer(amara, "From the desk " + tag, "reply")).Should().Be((desk, "tomas@acme.test", ""));
    }

    [Fact]
    public async Task An_assistant_sends_for_a_colleague_only_as_far_as_allowed()
    {
        // P-MAIL-19, with the same rules as a shared mailbox: "on behalf" names the assistant in Sender, "send as" does not.
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var david = await Client("david@acme.test");
        var boss = await Db(db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.PrimaryEmail == "sofia@acme.test"));
        var davidId = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "david@acme.test").Select(u => u.Id).SingleAsync());
        var box = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(b => b.OwnerId == boss.Id).Select(b => b.Id).SingleAsync());
        Task Grant(bool sendAs, bool onBehalf) => Db(db => db.MailboxDelegates.IgnoreQueryFilters().Where(x => x.OwnerUserId == boss.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(d => d.CanSendAs, sendAs).SetProperty(d => d.CanSendOnBehalf, onBehalf)));
        async Task<List<(string Address, string Kind)>> Options(string query = "") => (await Data(await david.GetAsync("/api/v1/mail/compose/from-options" + query))).EnumerateArray()
            .Select(o => (o.GetProperty("address").GetString()!, o.GetProperty("kind").GetString()!)).ToList();
        async Task<string> Send(string subject)
        {
            var d = await SaveDraft(david, new { from = boss.PrimaryEmail, to = new[] { new { address = "amara@acme.test" } }, subject, html = "<p>x</p>", attachments = Array.Empty<object>() });
            var id = (await Data(await david.PostAsJsonAsync($"/api/v1/mail/drafts/{d}/send", new { }))).GetProperty("outgoingId").GetGuid();
            await MakeDue(id);
            await Dispatcher.RunOnceAsync(default);
            var rfcId = (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == id))).RfcMessageId.Trim('<', '>');
            var (tenant, mailbox, message) = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                                              join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                                              join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                                              where u.PrimaryEmail == "amara@acme.test" && m.RfcMessageId == rfcId
                                                              select new ValueTuple<Guid, Guid, Guid>(m.TenantId, m.MailboxId, m.Id)).SingleAsync());
            await using var scope = stack.ApiScope();
            using var raw = new MemoryStream();
            (await scope.ServiceProvider.GetRequiredService<PgMailStore>().CopyRawAsync(PgMailStore.SystemAccess(tenant, mailbox), message, raw)).Should().BeTrue();
            return Encoding.UTF8.GetString(raw.ToArray());
        }

        async Task<int> Program(string headers)
        {
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
            var login = new BlueMail.Application.Features.MailAccess.MailLogin(davidId, boss.TenantId, "david@acme.test", "", null, null);
            return (await submit.SubmitAsync(login, ["amara@acme.test"], new MemoryStream(Encoding.ASCII.GetBytes(
                headers + $"To: amara@acme.test\r\nSubject: p {tag}\r\nMessage-ID: <{Guid.NewGuid():N}@acme.test>\r\n\r\nx\r\n")), CancellationToken.None)).Code;
        }

        (await Options()).Should().NotContain(o => o.Address == boss.PrimaryEmail);
        (await Program($"From: {boss.PrimaryEmail}\r\n")).Should().Be(550);
        await Db(async db =>
        {
            db.MailboxDelegates.Add(new BlueMail.Domain.Identity.MailboxDelegate { TenantId = boss.TenantId, OwnerUserId = boss.Id, UserId = davidId, CanRead = true });
            return await db.SaveChangesAsync();
        });
        try
        {
            (await Options()).Should().NotContain(o => o.Address == boss.PrimaryEmail, "reading is not sending");
            await Grant(false, true);
            (await Options()).Should().Contain((boss.PrimaryEmail, "onBehalf"));
            (await Send("Behalf " + tag)).Should().Contain("Sender: ").And.Contain("david@acme.test");
            (await Program($"From: {boss.PrimaryEmail}\r\n"), await Program($"From: {boss.PrimaryEmail}\r\nSender: david@acme.test\r\n")).Should().Be((550, 250));

            await Grant(true, false);
            (await Options())[0].Address.Should().Be("david@acme.test");
            (await Options($"?mailboxId={box}"))[0].Should().Be((boss.PrimaryEmail, "shared"), "new mail in the opened mailbox starts from its address");
            (await Send("As " + tag)).Should().Contain($"<{boss.PrimaryEmail}>").And.Contain("?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(boss.DisplayName)) + "?=").And.NotContain("david@acme.test");
        }
        finally
        {
            await Db(db => db.MailboxDelegates.IgnoreQueryFilters().Where(x => x.OwnerUserId == boss.Id).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task What_an_administrator_sets_for_a_shared_mailbox_acts()
    {
        // P-MAIL-21: forwarding, the automatic reply, copies of what members send with its address, and mail programs.
        using var olivia = await Client("olivia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var desk = $"hotro-{tag}@acme.test";
        var tenant = (await Data(await olivia.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        var sid = await stack.AddResourceAccountAsync(tenant, "SHARED_MAILBOX", desk, "Hỗ trợ");
        Task<Guid> Id(string email) => Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == email).Select(u => u.Id).SingleAsync());
        var (jonasId, joaoId) = (await Id("jonas@acme.test"), await Id("joao@acme.test"));
        (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = jonasId, canRead = true, canSendAs = true, canSendOnBehalf = false })).EnsureSuccessStatusCode();
        (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = joaoId, canRead = true, canSendAs = false, canSendOnBehalf = true })).EnsureSuccessStatusCode();

        async Task<int> Count(string owner, string subject, string label)
        {
            var id = owner == desk ? sid : await Id(owner);
            return await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                   join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                   join ml in db.MessageLabels.IgnoreQueryFilters() on m.Id equals ml.MessageId
                                   join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                   where b.OwnerId == id && m.Subject == subject && m.ExpungedAt == null && l.SystemKey == label
                                   select m.Id).CountAsync());
        }

        async Task Send(string who, string? from, string subject, params string[] to)
        {
            using var api = await Client(who);
            var d = await SaveDraft(api, new { from, to = to.Select(a => new { address = a }).ToArray(), subject, html = "<p>x</p>", attachments = Array.Empty<object>() });
            await MakeDue((await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{d}/send", new { }))).GetProperty("outgoingId").GetGuid());
            await Dispatcher.RunOnceAsync(default);
        }

        // What the person it once belonged to had set for themselves does not act.
        await Db(async db =>
        {
            db.ForwardingAddresses.Add(new BlueMail.Domain.Mail.ForwardingAddress { TenantId = tenant, UserId = sid, TargetEmail = "priya@acme.test", VerifiedAt = DateTimeOffset.UtcNow, IsActive = true, KeepCopy = false });
            db.Vacations.Add(new BlueMail.Domain.Mail.Vacation { TenantId = tenant, UserId = sid, Enabled = true, Html = "Đã nhận" });
            return await db.SaveChangesAsync();
        });
        await Send("lucas@acme.test", null, "Before " + tag, desk);
        (await Count(desk, "Before " + tag, SystemLabels.Inbox), await Count("priya@acme.test", "Before " + tag, SystemLabels.Inbox), await Count("lucas@acme.test", "Auto: Before " + tag, SystemLabels.Inbox))
            .Should().Be((1, 0, 0));

        await Db(db => db.ForwardingAddresses.IgnoreQueryFilters().Where(f => f.UserId == sid).ExecuteUpdateAsync(f => f.SetProperty(x => x.AdminSetAt, DateTimeOffset.UtcNow)));
        await Db(db => db.Vacations.IgnoreQueryFilters().Where(f => f.UserId == sid).ExecuteUpdateAsync(f => f.SetProperty(x => x.AdminSetAt, DateTimeOffset.UtcNow)));
        await Send("lucas@acme.test", null, "After " + tag, desk);
        (await Count(desk, "After " + tag, SystemLabels.Inbox), await Count(desk, "After " + tag, SystemLabels.Trash), await Count("priya@acme.test", "After " + tag, SystemLabels.Inbox), await Count("lucas@acme.test", "Auto: After " + tag, SystemLabels.Inbox))
            .Should().Be((0, 1, 1, 1), "forwarded, no copy is kept in the Inbox, and the sender gets the automatic reply");
        await Db(db => db.ForwardingAddresses.IgnoreQueryFilters().Where(f => f.UserId == sid).ExecuteUpdateAsync(f => f.SetProperty(x => x.KeepCopy, true)));
        await Send("lucas@acme.test", null, "Kept " + tag, desk);
        (await Count(desk, "Kept " + tag, SystemLabels.Inbox), await Count("priya@acme.test", "Kept " + tag, SystemLabels.Inbox), await Count("lucas@acme.test", "Auto: Kept " + tag, SystemLabels.Inbox))
            .Should().Be((1, 1, 0), "answered once already");

        // Copies of what members send: off as in Exchange, then on for "send as" only.
        await Send("jonas@acme.test", desk, "No copy " + tag, "amara@acme.test");
        (await Count(desk, "No copy " + tag, SystemLabels.Sent)).Should().Be(0);
        await Db(db => db.SharedMailboxes.IgnoreQueryFilters().Where(s => s.Id == sid).ExecuteUpdateAsync(s => s.SetProperty(x => x.SaveSentAs, true)));
        await Send("jonas@acme.test", desk, "Copy " + tag, "amara@acme.test", desk);
        (await Count(desk, "Copy " + tag, SystemLabels.Sent), await Count(desk, "Copy " + tag, SystemLabels.Inbox), await Count("jonas@acme.test", "Copy " + tag, SystemLabels.Sent), await Count("amara@acme.test", "Copy " + tag, SystemLabels.Inbox))
            .Should().Be((1, 1, 1, 1), "also when the mailbox is one of the recipients");
        await Send("joao@acme.test", desk, "Behalf " + tag, "amara@acme.test");
        (await Count(desk, "Behalf " + tag, SystemLabels.Sent)).Should().Be(0, "the other switch is off");
        await Db(db => db.SharedMailboxes.IgnoreQueryFilters().Where(s => s.Id == sid).ExecuteUpdateAsync(s => s.SetProperty(x => x.SaveSentOnBehalf, true)));
        await Send("joao@acme.test", desk, "Behalf on " + tag, "amara@acme.test");
        (await Count(desk, "Behalf on " + tag, SystemLabels.Sent)).Should().Be(1);

        // Mail programs.
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
        var login = new BlueMail.Application.Features.MailAccess.MailLogin(jonasId, tenant, "jonas@acme.test", "", null, null);
        var raw = Encoding.ASCII.GetBytes($"From: {desk}\r\nTo: amara@acme.test\r\nSubject: Program {tag}\r\nMessage-ID: <{Guid.NewGuid():N}@acme.test>\r\n\r\nx\r\n");
        Task Programs(bool on) => Db(db => db.Mailboxes.IgnoreQueryFilters().Where(b => b.OwnerId == sid).ExecuteUpdateAsync(b => b.SetProperty(x => x.ImapEnabled, on)));
        await Programs(false);
        (await submit.SubmitAsync(login, ["amara@acme.test"], new MemoryStream(raw), CancellationToken.None)).Code.Should().Be(550, "the shared mailbox is closed to mail programs");
        await Programs(true);
        for (var i = 0; i < 2; i++)
        {
            (await submit.SubmitAsync(login, ["amara@acme.test"], new MemoryStream(raw), CancellationToken.None)).Code.Should().Be(250);
        }

        (await Count(desk, "Program " + tag, SystemLabels.Sent)).Should().Be(1, "once, also when the program submits again");
        await Db(db => db.SharedMailboxMembers.IgnoreQueryFilters().Where(m => m.SharedMailboxId == sid).ExecuteDeleteAsync()); // others count what they may open
    }

    [Fact]
    public async Task Shared_mailbox_is_listed_opened_and_sent_from_on_behalf_with_a_sender_header()
    {
        using var olivia = await Client("olivia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var address = $"support-{tag}@acme.test";
        // Shared mailboxes start at BlueID (resource accounts, contract 1.19 section 13).
        var sid = await stack.AddResourceAccountAsync((await Data(await olivia.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid(), "SHARED_MAILBOX", address, "Support");
        var tomasId = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "tomas@acme.test").Select(u => u.Id).SingleAsync());
        (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = tomasId, canRead = true, canSendAs = false, canSendOnBehalf = true }))
            .EnsureSuccessStatusCode();

        using var tomas = await Client("tomas@acme.test");
        var boxes = (await Data(await tomas.GetAsync("/api/v1/mail/mailboxes"))).EnumerateArray().ToList();
        boxes[0].GetProperty("kind").GetString().Should().Be("own");
        var shared = boxes.Single(b => b.GetProperty("email").GetString() == address);
        shared.GetProperty("canSendOnBehalf").GetBoolean().Should().BeTrue();
        var sharedId = shared.GetProperty("id").GetGuid();
        (await Data(await tomas.GetAsync($"/api/v1/mail/labels?mailboxId={sharedId}"))).GetProperty("labels").GetArrayLength().Should().BeGreaterThan(0);

        var options = await Data(await tomas.GetAsync("/api/v1/mail/compose/from-options"));
        options.EnumerateArray().Should().Contain(o => o.GetProperty("address").GetString() == address && o.GetProperty("kind").GetString() == "onBehalf");

        // The first one is what a new message starts with: from the open shared mailbox it was the person's own address (BUG-680).
        options[0].GetProperty("address").GetString().Should().Be("tomas@acme.test");
        var there = await Data(await tomas.GetAsync($"/api/v1/mail/compose/from-options?mailboxId={sharedId}"));
        there[0].GetProperty("address").GetString().Should().Be(address);
        there.GetArrayLength().Should().Be(options.GetArrayLength());

        // Sent "on behalf": From is the shared mailbox, Sender is tomas (RFC 5322 3.6.2).
        var d = await SaveDraft(tomas, new
        {
            from = address, to = new[] { new { address = "amara@acme.test" } }, subject = "On behalf " + tag, html = "<p>Hello</p>", attachments = Array.Empty<object>(),
        });
        var s = await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/drafts/{d}/send", new { }));
        await MakeDue(s.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        // (amara receives: jonas's mailbox must stay empty for Phase1Tests.)
        using var amara = await Client("amara@acme.test");
        using var jonas = await Client("jonas@acme.test");
        var conv = (await Data(await amara.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
            .First(c => c.GetProperty("subject").GetString() == "On behalf " + tag);
        var thread = await Data(await amara.GetAsync($"/api/v1/mail/threads/{conv.GetProperty("threadId").GetGuid()}"));
        var msg = thread.GetProperty("messages")[0];
        msg.GetProperty("message").GetProperty("from").GetProperty("address").GetString().Should().Be(address);
        using var anon = stack.Api.CreateClient();
        var raw = await anon.GetStringAsync(new Uri(msg.GetProperty("rawUrl").GetString()!, UriKind.RelativeOrAbsolute) is { IsAbsoluteUri: true } u ? u.PathAndQuery : msg.GetProperty("rawUrl").GetString()!);
        raw.Should().Contain("Sender: ").And.Contain("tomas@acme.test");

        // A mail program may send on behalf too, but only saying so: tomas's own address in Sender (BUG-206).
        var tomasUser = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == tomasId));
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var submit = ActivatorUtilities.CreateInstance<RawSubmission>(scope.ServiceProvider);
            var login = new BlueMail.Application.Features.MailAccess.MailLogin(tomasUser.Id, tomasUser.TenantId, tomasUser.PrimaryEmail, "", null, null);
            Task<SubmissionReply> Submit(string headers) => submit.SubmitAsync(login, ["amara@acme.test"], new MemoryStream(Encoding.ASCII.GetBytes(
                headers + $"To: amara@acme.test\r\nSubject: program {tag}\r\nMessage-ID: <{Guid.NewGuid():N}@acme.test>\r\n\r\nx\r\n")), CancellationToken.None);
            var asShared = await Submit($"From: {address}\r\n");
            asShared.Code.Should().Be(550, asShared.Text);
            (await Submit($"From: {address}\r\nSender: {address}\r\n")).Code.Should().Be(550);
            var onBehalf = await Submit($"From: {address}\r\nSender: tomas@acme.test\r\n");
            onBehalf.Code.Should().Be(250, onBehalf.Text);
        }

        // Unsubscribing the shared mailbox from a list: tomas may not send as it, so no mail goes out, and never one from tomas's
        // own address (that would tell the list who reads the shared mailbox, BUG-205); the page is offered instead.
        DeliveredMessage news;
        await using (var scope = stack.ApiScope())
        {
            var sharedTenant = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(b => b.Id == sharedId).Select(b => b.TenantId).SingleAsync());
            var bytes = Encoding.UTF8.GetBytes($"From: news@shop.test\r\nTo: {address}\r\nList-Unsubscribe: <mailto:leave.{tag}@shop.test?subject=stop>, <https://shop.test/u>\r\nSubject: n {tag}\r\nMessage-ID: <n{tag}@shop.test>\r\n\r\nx\r\n");
            var ms = new MemoryStream(bytes);
            var facts = MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(ms), ms);
            ms.Position = 0;
            news = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(
                new DeliveryRequest(sharedTenant, ms, facts, [new MailboxDelivery(sharedId, [SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0];
        }

        var unsubscribed = await Data(await tomas.PostAsync($"/api/v1/mail/messages/{news.MessageId}/unsubscribe?mailboxId={sharedId}", null));
        unsubscribed.GetProperty("outcome").GetString().Should().Be("OPEN_URL");
        (await Db(db => db.OutboundRecipients.IgnoreQueryFilters().AnyAsync(x => x.Rcpt == $"leave.{tag}@shop.test"))).Should().BeFalse();

        // With "send as", a read receipt for mail the shared mailbox got by Bcc answers as the shared mailbox, not as tomas.
        (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = tomasId, canRead = true, canSendAs = true, canSendOnBehalf = false }))
            .EnsureSuccessStatusCode();
        DeliveredMessage asked;
        await using (var scope = stack.ApiScope())
        {
            var sharedTenant = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(b => b.Id == sharedId).Select(b => b.TenantId).SingleAsync());
            var bytes = Encoding.UTF8.GetBytes($"From: news.{tag}@shop.test\r\nTo: list.{tag}@shop.test\r\nDisposition-Notification-To: news.{tag}@shop.test\r\nSubject: r {tag}\r\nMessage-ID: <r{tag}@shop.test>\r\n\r\nx\r\n");
            var ms = new MemoryStream(bytes);
            var facts = MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(ms), ms);
            ms.Position = 0;
            asked = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(
                new DeliveryRequest(sharedTenant, ms, facts, [new MailboxDelivery(sharedId, [SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0];
        }

        (await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/messages/{asked.MessageId}/read-receipt?mailboxId={sharedId}", new { send = true })))
            .GetProperty("outcome").GetString().Should().Be("SENT");
        var mdn = await Db(db => (from r in db.OutboundRecipients.IgnoreQueryFilters()
                                  join o in db.OutboundMessages.IgnoreQueryFilters() on r.OutboundMessageId equals o.Id
                                  where r.Rcpt == $"news.{tag}@shop.test"
                                  select o).AsNoTracking().SingleAsync());
        var mdnBytes = new MemoryStream();
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(mdn.TenantId, mdn.BlobSha256, mdnBytes);
        }

        var mdnFrom = BlueMail.Mime.MimeMessage.Parse(mdnBytes.ToArray()).Headers.Text("From");
        mdnFrom.Should().Contain(address).And.NotContain("tomas@acme.test");

        // So does an answer to a meeting invitation the shared mailbox got through a list.
        DeliveredMessage invitation;
        await using (var scope = stack.ApiScope())
        {
            var sharedTenant = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(b => b.Id == sharedId).Select(b => b.TenantId).SingleAsync());
            var ics = $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//x//x//EN\r\nMETHOD:REQUEST\r\nBEGIN:VEVENT\r\nUID:inv-{tag}@shop.test\r\nDTSTAMP:20261201T000000Z\r\n"
                      + $"DTSTART:20270110T030000Z\r\nDTEND:20270110T040000Z\r\nSUMMARY:Meet {tag}\r\nORGANIZER:mailto:org.{tag}@shop.test\r\n"
                      + $"ATTENDEE;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:list.{tag}@shop.test\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
            var bytes = new BlueMail.Mime.MessageBuilder
            {
                From = new BlueMail.Mime.MailboxAddress(null, $"org.{tag}@shop.test"), To = [new BlueMail.Mime.MailboxAddress(null, $"list.{tag}@shop.test")],
                Subject = "Meet " + tag, MessageId = $"<inv{tag}@shop.test>", Date = DateTimeOffset.UtcNow, TextBody = "Meet", Calendar = ("REQUEST", ics),
            }.ToBytes();
            var ms = new MemoryStream(bytes);
            var facts = MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(ms), ms);
            ms.Position = 0;
            invitation = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(
                new DeliveryRequest(sharedTenant, ms, facts, [new MailboxDelivery(sharedId, [SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0];
        }

        (await tomas.PostAsJsonAsync($"/api/v1/mail/messages/{invitation.MessageId}/invite/respond?mailboxId={sharedId}", new { response = "ACCEPTED" }))
            .EnsureSuccessStatusCode();
        var rsvp = await Db(db => (from r in db.OutboundRecipients.IgnoreQueryFilters()
                                   join o in db.OutboundMessages.IgnoreQueryFilters() on r.OutboundMessageId equals o.Id
                                   where r.Rcpt == $"org.{tag}@shop.test"
                                   select o).AsNoTracking().SingleAsync());
        rsvp.EnvelopeFrom.Should().Be(address);

        // Allowed to send as it but not to read it: compose suggestions and the snoozed list do not show what the mail says (BUG-234).
        // Suggested are those the mailbox answered (BUG-342).
        await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == asked.MessageId).ExecuteUpdateAsync(m => m.SetProperty(x => x.Answered, true)));
        (await Data(await tomas.GetAsync($"/api/v1/mail/compose/suggest?q=news.{tag}&mailboxId={sharedId}"))).EnumerateArray()
            .Should().Contain(s => s.GetProperty("kind").GetString() == "recent", "the shared mailbox's correspondents are suggested to a reader");
        (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = tomasId, canRead = false, canSendAs = true, canSendOnBehalf = false }))
            .EnsureSuccessStatusCode();
        (await Data(await tomas.GetAsync($"/api/v1/mail/compose/suggest?q=news.{tag}&mailboxId={sharedId}"))).EnumerateArray()
            .Should().NotContain(s => s.GetProperty("kind").GetString() == "recent", "who writes to the shared mailbox is its mail");
        (await tomas.GetAsync($"/api/v1/mail/snoozed?mailboxId={sharedId}")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a refusal, not a server fault (BUG-240)");

        // Someone without a grant cannot open it.
        (await jonas.GetAsync($"/api/v1/mail/conversations?mailboxId={sharedId}&limit=10")).IsSuccessStatusCode.Should().BeFalse();
        (await Data(await jonas.GetAsync("/api/v1/mail/mailboxes"))).GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Clean_up_finds_the_message_a_reply_quotes_in_full()
    {
        var subject = "Clean up " + Guid.NewGuid().ToString("N")[..6];
        using var ivan = await Client("ivan@acme.test");
        var d = await SaveDraft(ivan, new
        {
            to = new[] { new { address = "jiwoo@acme.test" } }, subject, html = "<p>Please review the network equipment quote for Q4 before Friday.</p>",
            attachments = Array.Empty<object>(),
        });
        var s = await Data(await ivan.PostAsJsonAsync($"/api/v1/mail/drafts/{d}/send", new { }));
        await MakeDue(s.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        // jiwoo replies; the reply quotes ivan's message (blockquote prefilled by the server).
        using var jiwoo = await Client("jiwoo@acme.test");
        var original = (await Data(await jiwoo.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
            .First(c => c.GetProperty("subject").GetString() == subject).GetProperty("latestMessageId").GetGuid();
        var reply = await Data(await jiwoo.GetAsync($"/api/v1/mail/compose/from-message/{original}?mode=reply"));
        reply.GetProperty("html").GetString().Should().Contain("network equipment quote", "the reply is prefilled with the quoted original");
        var state = JsonSerializer.Deserialize<Dictionary<string, object?>>(reply.GetRawText())!;
        state["html"] = "<p>Looks good, approved.</p>" + reply.GetProperty("html").GetString();
        var rd = await Data(await jiwoo.PostAsJsonAsync("/api/v1/mail/drafts", new { state }));
        var rs = await Data(await jiwoo.PostAsJsonAsync($"/api/v1/mail/drafts/{rd.GetProperty("id").GetGuid()}/send", new { }));
        await MakeDue(rs.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        var conv = (await Data(await ivan.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
            .First(c => c.GetProperty("subject").GetString()!.EndsWith(subject, StringComparison.Ordinal));
        var threadId = conv.GetProperty("threadId").GetGuid();
        var messages = (await Data(await ivan.GetAsync($"/api/v1/mail/threads/{threadId}"))).GetProperty("messages").EnumerateArray()
            .Select(m => m.GetProperty("message").GetProperty("id").GetGuid()).ToList();
        messages.Should().HaveCount(2);
        var redundant = (await Data(await ivan.GetAsync($"/api/v1/mail/threads/{threadId}/redundant"))).EnumerateArray().Select(x => x.GetGuid()).ToList();
        redundant.Should().Equal(messages[0]);

        // BUG-682: the reply that quotes it is in Trash: with both there, the text was gone after 30 days.
        async Task Do(string action) =>
            (await ivan.PostAsJsonAsync("/api/v1/mail/actions", new { action, messageIds = new[] { messages[1] } })).EnsureSuccessStatusCode();
        await Do("trash");
        (await Data(await ivan.GetAsync($"/api/v1/mail/threads/{threadId}/redundant"))).GetArrayLength().Should().Be(0);
        await Do("untrash");
        (await Data(await ivan.GetAsync($"/api/v1/mail/threads/{threadId}/redundant"))).GetArrayLength().Should().Be(1);

        using var david = await Client("david@acme.test");
        (await david.GetAsync($"/api/v1/mail/threads/{threadId}/redundant")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Forward_as_attachment_carries_the_whole_original_and_only_from_my_own_mailbox()
    {
        using var ivan = await Client("ivan@acme.test");
        var d = await SaveDraft(ivan, new
        {
            to = new[] { new { address = "jiwoo@acme.test" } }, subject = "Hợp đồng mẫu", html = "<p>Bản nháp hợp đồng</p>", attachments = Array.Empty<object>(),
        });
        var s = await Data(await ivan.PostAsJsonAsync($"/api/v1/mail/drafts/{d}/send", new { }));
        await MakeDue(s.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        using var jiwoo = await Client("jiwoo@acme.test");
        var list = await Data(await jiwoo.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var original = list.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == "Hợp đồng mẫu").GetProperty("latestMessageId").GetGuid();

        var fwd = await Data(await jiwoo.GetAsync($"/api/v1/mail/compose/from-message/{original}?mode=forwardAttachment"));
        fwd.GetProperty("subject").GetString().Should().Be("Fwd: Hợp đồng mẫu");
        fwd.GetProperty("html").GetString().Should().NotContain("Bản nháp hợp đồng", "the original travels as a file, not quoted");
        var att = fwd.GetProperty("attachments").EnumerateArray().Should().ContainSingle().Subject;
        att.GetProperty("kind").GetString().Should().Be("message");
        att.GetProperty("fileName").GetString().Should().Be("Hợp đồng mẫu.eml");

        // Another user cannot attach jiwoo's message by its id: the draft is built from their own mailbox only.
        using var david = await Client("david@acme.test");
        // (Saving a draft builds the real message, so it is refused right there.)
        var refused = await david.PostAsJsonAsync("/api/v1/mail/drafts", new
        {
            state = new
            {
                to = new[] { new { address = "david@acme.test" } }, subject = "x", html = "<p>x</p>",
                attachments = new[] { new { kind = "message", messageId = original, fileName = "x.eml", contentType = "message/rfc822", size = 10 } },
            },
        });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("attachment_missing");

        var state = JsonSerializer.Deserialize<Dictionary<string, object?>>(fwd.GetRawText())!;
        state["to"] = new[] { new { address = "david@acme.test" } };
        var fd = await Data(await jiwoo.PostAsJsonAsync("/api/v1/mail/drafts", new { state }));
        var fs = await Data(await jiwoo.PostAsJsonAsync($"/api/v1/mail/drafts/{fd.GetProperty("id").GetGuid()}/send", new { }));
        await MakeDue(fs.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        var inbox = await Data(await david.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var conv = inbox.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == "Fwd: Hợp đồng mẫu");
        var thread = await Data(await david.GetAsync($"/api/v1/mail/threads/{conv.GetProperty("threadId").GetGuid()}"));
        var file = thread.GetProperty("messages")[0].GetProperty("attachments").EnumerateArray()
            .Should().ContainSingle(a => a.GetProperty("contentType").GetString() == "message/rfc822").Subject;
        file.GetProperty("fileName").GetString().Should().Be("Hợp đồng mẫu.eml");
        using var anon = stack.Api.CreateClient();
        var url = new Uri(file.GetProperty("downloadUrl").GetString()!, UriKind.RelativeOrAbsolute);
        var eml = await anon.GetStringAsync(url.IsAbsoluteUri ? url.PathAndQuery : url.OriginalString);
        eml.Should().Contain("Subject: =?").And.Contain("Message-ID:");
    }

    [Fact]
    public async Task Only_a_member_who_may_send_from_a_shared_mailbox_recalls_its_mail()
    {
        // BUG-366: recall removes copies from colleagues' mailboxes, in the name of the mailbox that sent them; it asked only for the
        // right to change the shared mailbox, so a member who may read it but not send from it could take back what others sent.
        using var olivia = await Client("olivia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var address = $"desk-{tag}@acme.test";
        var sid = await stack.AddResourceAccountAsync((await Data(await olivia.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid(), "SHARED_MAILBOX", address, "Desk");
        var tomasId = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "tomas@acme.test").Select(u => u.Id).SingleAsync());
        var amaraId = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "amara@acme.test").Select(u => u.Id).SingleAsync());
        (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = tomasId, canRead = true, canSendAs = true, canSendOnBehalf = false }))
            .EnsureSuccessStatusCode();
        (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = amaraId, canRead = true, canSendAs = false, canSendOnBehalf = false }))
            .EnsureSuccessStatusCode();

        using var tomas = await Client("tomas@acme.test");
        var sharedId = (await Data(await tomas.GetAsync("/api/v1/mail/mailboxes"))).EnumerateArray().Single(b => b.GetProperty("email").GetString() == address)
            .GetProperty("id").GetGuid();
        var d = (await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/drafts?mailboxId={sharedId}", new
        {
            state = new { from = address, to = new[] { new { address = "priya@acme.test" } }, subject = "Desk " + tag, html = "<p>x</p>", attachments = Array.Empty<object>() },
        }))).GetProperty("id").GetGuid();
        var s = await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/drafts/{d}/send?mailboxId={sharedId}", new { }));
        var outgoingId = s.GetProperty("outgoingId").GetGuid();
        await MakeDue(outgoingId);
        await Dispatcher.RunOnceAsync(default);
        var rfcId = (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId))).RfcMessageId.Trim('<', '>');
        var sent = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == sharedId && m.RfcMessageId == rfcId).Select(m => m.Id).SingleAsync());

        using var amara = await Client("amara@acme.test");
        (await amara.PostAsync($"/api/v1/mail/messages/{sent}/recall?mailboxId={sharedId}", null)).IsSuccessStatusCode.Should().BeFalse();
        (await CountMessages("priya@acme.test", rfcId, SystemLabels.Inbox)).Should().Be(1, "a reader of the shared mailbox takes nothing back");
        await Data(await tomas.PostAsync($"/api/v1/mail/messages/{sent}/recall?mailboxId={sharedId}", null));
        (await CountMessages("priya@acme.test", rfcId, SystemLabels.Inbox)).Should().Be(0);
    }

    [Fact]
    public async Task Recall_removes_unread_internal_copies_and_reports_each_recipient()
    {
        using var priya = await Client("priya@acme.test");
        var subject = "Gửi nhầm " + Guid.NewGuid().ToString("N")[..8];
        var draftId = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)null, address = "tomas@acme.test" }, new { name = (string?)null, address = "partner1@partner.test" } },
            cc = new[] { new { name = (string?)null, address = "amara@acme.test" } },
            subject,
            html = "<p>Bảng lương</p>",
        });
        var send = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }));
        var outgoingId = send.GetProperty("outgoingId").GetGuid();
        await MakeDue(outgoingId);
        await Dispatcher.RunOnceAsync(default);
        var rfcId = (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId))).RfcMessageId.Trim('<', '>');
        (await CountMessages("amara@acme.test", rfcId, SystemLabels.Inbox)).Should().Be(1);

        // tomas opens it; amara does not.
        using var tomas = await Client("tomas@acme.test");
        var copy = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                   join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                   join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                   where u.PrimaryEmail == "tomas@acme.test" && m.RfcMessageId == rfcId
                                   select m.Id).SingleAsync());
        (await tomas.PostAsJsonAsync("/api/v1/mail/actions", new { action = "markRead", messageIds = new[] { copy } })).EnsureSuccessStatusCode();

        // Only the sender's own copy can be recalled: tomas cannot recall the one he received, nor see priya's.
        var sent = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                   join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                   join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                   where u.PrimaryEmail == "priya@acme.test" && m.RfcMessageId == rfcId
                                   select m.Id).SingleAsync());
        var notMine = await tomas.PostAsync($"/api/v1/mail/messages/{copy}/recall", null);
        notMine.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await notMine.Content.ReadAsStringAsync()).Should().Contain("recall_not_sent_here");
        (await tomas.PostAsync($"/api/v1/mail/messages/{sent}/recall", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Amara's mailbox cannot be changed now: the report says so, the others are answered, and the recall is recorded (BUG-515).
        var amara = await Db(db => (from b in db.Mailboxes.IgnoreQueryFilters()
                                    join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                    where u.PrimaryEmail == "amara@acme.test"
                                    select b.Id).SingleAsync());
        await using (await stack.RefuseWritesAsync(amara))
        {
            var part = await Data(await priya.PostAsync($"/api/v1/mail/messages/{sent}/recall", null));
            part.GetProperty("recipients").EnumerateArray().Select(r => (r.GetProperty("address").GetString(), r.GetProperty("outcome").GetString()))
                .Should().BeEquivalentTo([("tomas@acme.test", "READ"), ("amara@acme.test", "FAILED"), ("partner1@partner.test", "EXTERNAL")]);
        }

        (await Db(db => db.AuditLogs.IgnoreQueryFilters().Where(a => a.Action == "mail.recall" && a.EntityId == sent.ToString()).Select(a => a.Result).ToListAsync()))
            .Should().Equal(Domain.Audit.AuditResult.Failure);

        var result = await Data(await priya.PostAsync($"/api/v1/mail/messages/{sent}/recall", null));
        var outcomes = result.GetProperty("recipients").EnumerateArray()
            .ToDictionary(r => r.GetProperty("address").GetString()!, r => r.GetProperty("outcome").GetString());
        outcomes.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["tomas@acme.test"] = "READ", ["amara@acme.test"] = "RECALLED", ["partner1@partner.test"] = "EXTERNAL",
        });
        (await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                         join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                         join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                         where u.PrimaryEmail == "amara@acme.test" && m.RfcMessageId == rfcId && m.DeletedAt == null
                         select m.Id).AnyAsync())).Should().BeFalse("the unread copy is gone");
        (await Db(db => db.Messages.IgnoreQueryFilters().AnyAsync(m => m.Id == copy && m.DeletedAt == null))).Should().BeTrue("a read copy stays");
        (await Db(db => db.Messages.IgnoreQueryFilters().AnyAsync(m => m.Id == sent && m.DeletedAt == null))).Should().BeTrue("the sender keeps the Sent copy");

        var again = await Data(await priya.PostAsync($"/api/v1/mail/messages/{sent}/recall", null));
        again.GetProperty("recipients").EnumerateArray().Single(r => r.GetProperty("address").GetString() == "amara@acme.test")
            .GetProperty("outcome").GetString().Should().Be("GONE");
    }

    [Theory]
    [InlineData(false, false, "RECALLED")]
    [InlineData(true, false, "PARTLY")]
    [InlineData(false, true, "PARTLY")]
    public async Task Recalling_from_a_group_tells_when_somebody_keeps_the_message(bool opened, bool outsideMember, string expected)
    {
        // BUG-742: "Recalled" for the whole group when a member had opened the message or got it outside the organisation.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (group, outside) = ($"recall-{tag}@acme.test", $"khach-{tag}@partner.test");
        using var olivia = await Client("olivia@acme.test");
        using var priya = await Client("priya@acme.test");
        var gid = (await Data(await olivia.PostAsJsonAsync("/api/v1/admin/groups",
            new { email = group, name = "Nhóm", description = (string?)null, whoCanPost = "ANYONE", allowExternal = true, moderated = false }))).GetGuid();
        try
        {
            foreach (var member in outsideMember ? new[] { "tomas@acme.test", "amara@acme.test", outside } : ["tomas@acme.test", "amara@acme.test"])
            {
                (await olivia.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = member, role = "MEMBER" })).EnsureSuccessStatusCode();
            }

            var draftId = await SaveDraft(priya, new { to = new[] { new { name = (string?)null, address = group } }, subject = "Nhóm " + tag, html = "<p>x</p>" });
            var outgoingId = (await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 }))).GetProperty("outgoingId").GetGuid();
            await MakeDue(outgoingId);
            await Dispatcher.RunOnceAsync(default);
            var rfcId = (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId))).RfcMessageId.Trim('<', '>');
            Task<Guid> CopyOf(string email) => Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                                         join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                                         join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                                         where u.PrimaryEmail == email && m.RfcMessageId == rfcId
                                                         select m.Id).SingleAsync());
            if (opened)
            {
                using var tomas = await Client("tomas@acme.test");
                (await tomas.PostAsJsonAsync("/api/v1/mail/actions", new { action = "markRead", messageIds = new[] { await CopyOf("tomas@acme.test") } })).EnsureSuccessStatusCode();
            }

            var sent = await CopyOf("priya@acme.test");
            async Task<string?> Recall() => (await Data(await priya.PostAsync($"/api/v1/mail/messages/{sent}/recall", null))).GetProperty("recipients").EnumerateArray()
                .Single().GetProperty("outcome").GetString();
            (await Recall()).Should().Be(expected);
            (await Recall()).Should().Be(opened ? "READ" : outsideMember ? "EXTERNAL" : "GONE", "what is left once the unread copies are gone");
        }
        finally
        {
            await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Rcpt == outside)
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, BlueMail.Domain.Mail.RecipientDeliveryStatus.Suppressed))); // not other tests' to deliver
            await olivia.DeleteAsync($"/api/v1/admin/groups/{gid}");
        }
    }

    [Fact]
    public async Task Voting_buttons_reach_the_recipient_and_a_vote_comes_back_in_the_conversation()
    {
        using var priya = await Client("priya@acme.test");
        var subject = "Duyệt ngân sách " + Guid.NewGuid().ToString("N")[..8];
        var draftId = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)null, address = "tomas@acme.test" } },
            subject,
            html = "<p>Anh duyệt giúp</p>",
            votingOptions = new[] { " Đồng ý ", "Từ chối", "đồng ý", "x" },
        });
        var draft = await Data(await priya.GetAsync($"/api/v1/mail/drafts/{draftId}"));
        draft.GetProperty("state").GetProperty("votingOptions").EnumerateArray().Select(o => o.GetString()).Should().Equal("Đồng ý", "Từ chối", "x");
        var send = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }));
        await MakeDue(send.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        using var tomas = await Client("tomas@acme.test");
        var list = await Data(await tomas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var conv = list.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == subject);
        var thread = await Data(await tomas.GetAsync($"/api/v1/mail/threads/{conv.GetProperty("threadId").GetGuid()}"));
        var request = thread.GetProperty("messages")[0].GetProperty("message");
        request.GetProperty("votingOptions").EnumerateArray().Select(o => o.GetString()).Should().Equal("Đồng ý", "Từ chối", "x");

        // The vote is a plain reply "Đồng ý: <subject>"; it threads with the request in priya's mailbox.
        var reply = await Data(await tomas.GetAsync($"/api/v1/mail/compose/from-message/{request.GetProperty("id").GetGuid()}?mode=reply"));
        var vote = JsonSerializer.Deserialize<Dictionary<string, object?>>(reply.GetRawText())!;
        vote["subject"] = "Đồng ý: " + subject;
        vote["html"] = "<p>Đồng ý</p>";
        var voteDraft = await Data(await tomas.PostAsJsonAsync("/api/v1/mail/drafts", new { state = vote }));
        var voteSend = await Data(await tomas.PostAsJsonAsync($"/api/v1/mail/drafts/{voteDraft.GetProperty("id").GetGuid()}/send", new { undoSeconds = 5 }));
        await MakeDue(voteSend.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        var mine = await Data(await priya.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var myConv = mine.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString()!.EndsWith(subject, StringComparison.Ordinal));
        var myThread = await Data(await priya.GetAsync($"/api/v1/mail/threads/{myConv.GetProperty("threadId").GetGuid()}"));
        var subjects = myThread.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("message").GetProperty("subject").GetString()).ToList();
        subjects.Should().Contain(subject).And.Contain("Đồng ý: " + subject);
        myThread.GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("message").GetProperty("subject").GetString() == "Đồng ý: " + subject)
            .GetProperty("message").GetProperty("votingOptions").ValueKind.Should().Be(JsonValueKind.Null, "a vote offers no buttons itself");
    }

    [Fact]
    public async Task Direct_replies_to_sets_reply_to_and_answers_go_there()
    {
        using var priya = await Client("priya@acme.test");
        var subject = "Trả lời về nhóm " + Guid.NewGuid().ToString("N")[..8];
        var bad = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)null, address = "tomas@acme.test" } },
            replyTo = new[] { new { name = (string?)null, address = "not an address" } },
            subject,
        });
        (await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{bad}/send", new { undoSeconds = 5 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var draftId = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)null, address = "tomas@acme.test" } },
            replyTo = new[] { new { name = (string?)"Nhóm dự án", address = "amara@acme.test" } },
            subject,
            html = "<p>Trả lời giúp về chị Amara</p>",
        });
        var send = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }));
        await MakeDue(send.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        using var tomas = await Client("tomas@acme.test");
        var list = await Data(await tomas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var conv = list.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == subject);
        var thread = await Data(await tomas.GetAsync($"/api/v1/mail/threads/{conv.GetProperty("threadId").GetGuid()}"));
        var msg = thread.GetProperty("messages")[0].GetProperty("message");
        msg.GetProperty("replyTo")[0].GetProperty("address").GetString().Should().Be("amara@acme.test");
        var reply = await Data(await tomas.GetAsync($"/api/v1/mail/compose/from-message/{msg.GetProperty("id").GetGuid()}?mode=reply"));
        reply.GetProperty("to").EnumerateArray().Select(a => a.GetProperty("address").GetString()).Should().Equal("amara@acme.test");
    }

    [Fact]
    public async Task Delivery_receipt_reports_internal_delivery_once_and_asks_remote_servers_for_dsn()
    {
        using var priya = await Client("priya@acme.test");
        var subject = "Cần xác nhận đã nhận " + Guid.NewGuid().ToString("N")[..8];
        var draftId = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)null, address = "tomas@acme.test" }, new { name = (string?)null, address = "partner1@partner.test" } },
            subject,
            html = "<p>Hợp đồng</p>",
            deliveryReceipt = true,
        });
        var send = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }));
        var outgoingId = send.GetProperty("outgoingId").GetGuid();
        await MakeDue(outgoingId);
        await Dispatcher.RunOnceAsync(default);

        // A crash after the receipt: the retried dispatch does not report twice.
        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == outgoingId).ExecuteUpdateAsync(o => o
            .SetProperty(x => x.Status, OutgoingStatus.Submitting).SetProperty(x => x.ClaimedAt, DateTimeOffset.UtcNow.AddMinutes(-10))));
        await Dispatcher.RunOnceAsync(default);

        var receipts = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                       join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                       join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                       where u.PrimaryEmail == "priya@acme.test" && m.Subject == "Delivery Status Notification (Success)" && m.RfcMessageId!.StartsWith("dsn-ok-" + outgoingId.ToString("N"))
                                       select m.Snippet).ToListAsync());
        receipts.Should().ContainSingle();
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().SingleAsync(m => m.OutgoingId == outgoingId));
        queued.NotifySuccess.Should().BeTrue("the Internet recipients' servers are asked for a success notice");

        // Without the option nothing is reported.
        var plain = await SaveDraft(priya, new { to = new[] { new { name = (string?)null, address = "tomas@acme.test" } }, subject = subject + " (2)", html = "<p>x</p>" });
        var plainSend = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{plain}/send", new { undoSeconds = 5 }));
        await MakeDue(plainSend.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.RfcMessageId!.StartsWith("dsn-ok-" + plainSend.GetProperty("outgoingId").GetGuid().ToString("N"))))).Should().Be(0);
    }

    [Fact]
    public async Task Sensitivity_and_expiry_travel_with_the_message()
    {
        using var priya = await Client("priya@acme.test");
        var subject = "Mật " + Guid.NewGuid().ToString("N")[..8];
        var expires = DateTimeOffset.UtcNow.AddDays(3);
        var draftId = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)null, address = "tomas@acme.test" } },
            subject,
            html = "<p>Chỉ trong nội bộ</p>",
            sensitivity = "CONFIDENTIAL",
            expiresAt = expires,
        });
        var state = (await Data(await priya.GetAsync($"/api/v1/mail/drafts/{draftId}"))).GetProperty("state");
        state.GetProperty("sensitivity").GetString().Should().Be("confidential");
        var send = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }));
        await MakeDue(send.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        using var tomas = await Client("tomas@acme.test");
        var list = await Data(await tomas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var conv = list.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == subject);
        var message = (await Data(await tomas.GetAsync($"/api/v1/mail/threads/{conv.GetProperty("threadId").GetGuid()}"))).GetProperty("messages")[0].GetProperty("message");
        message.GetProperty("sensitivity").GetString().Should().Be("confidential");
        message.GetProperty("expiresAt").GetDateTimeOffset().Should().BeCloseTo(expires, TimeSpan.FromSeconds(1), "the Expires header has whole seconds");

        // An expiry in the past is not kept.
        var past = await SaveDraft(priya, new { to = new[] { new { name = (string?)null, address = "tomas@acme.test" } }, subject = subject + " 2", html = "<p>x</p>",
            expiresAt = DateTimeOffset.UtcNow.AddDays(-1) });
        (await Data(await priya.GetAsync($"/api/v1/mail/drafts/{past}"))).GetProperty("state").GetProperty("expiresAt").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Flag_for_recipients_arrives_flagged_with_a_follow_up_task()
    {
        using var priya = await Client("priya@acme.test");
        var subject = "Gắn cờ " + Guid.NewGuid().ToString("N")[..8];
        var due = new DateTimeOffset(2027, 1, 15, 10, 0, 0, TimeSpan.Zero);
        var draftId = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)null, address = "tomas@acme.test" } },
            subject,
            html = "<p>Anh xem giúp</p>",
            recipientFlag = "Follow up",
            recipientFlagDue = due,
        });
        var send = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }));
        await MakeDue(send.GetProperty("outgoingId").GetGuid());
        await Dispatcher.RunOnceAsync(default);

        using var tomas = await Client("tomas@acme.test");
        var list = await Data(await tomas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var conv = list.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == subject);
        conv.GetProperty("starred").GetBoolean().Should().BeTrue("it arrives flagged");
        var task = (await Data(await tomas.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Single(t => t.GetProperty("title").GetString() == subject);
        task.GetProperty("notes").GetString().Should().Be("Follow up");
        task.GetProperty("messageId").GetGuid().Should().Be(conv.GetProperty("latestMessageId").GetGuid());
        task.GetProperty("dueDate").GetString().Should().NotBeNull();
        await Data(await tomas.DeleteAsync($"/api/v1/tasks/{task.GetProperty("id").GetGuid()}"));
    }

    [Fact]
    public async Task Plain_text_mail_has_no_html_part()
    {
        using var priya = await Client("priya@acme.test");
        var subject = "Văn bản thuần " + Guid.NewGuid().ToString("N")[..8];
        var draftId = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)null, address = "partner1@partner.test" } },
            subject,
            html = "<p>Xin chào <b>anh</b></p><ul><li>một</li></ul>",
            plainText = true,
        });
        var send = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }));
        var outgoingId = send.GetProperty("outgoingId").GetGuid();
        await MakeDue(outgoingId);
        await Dispatcher.RunOnceAsync(default);
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().SingleAsync(m => m.OutgoingId == outgoingId));
        await using var scope = stack.ApiScope();
        var raw = new MemoryStream();
        await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(queued.TenantId, queued.BlobSha256, raw);
        var text = Encoding.UTF8.GetString(raw.ToArray());
        text.Should().NotContain("text/html").And.Contain("text/plain");
        // Mail other tests leave queued is not this test's to deliver.
        await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == queued.Id).ExecuteUpdateAsync(r => r.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddDays(1))));
    }

    [Fact]
    public async Task The_sent_copy_can_also_go_into_a_label()
    {
        using var priya = await Client("priya@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var label = (await Data(await priya.PostAsJsonAsync("/api/v1/mail/labels", new { name = "Dự án " + tag }))).GetGuid();
        var subject = "Lưu vào nhãn " + tag;
        var draftId = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)null, address = "tomas@acme.test" } }, subject, html = "<p>x</p>", saveSentLabelId = label,
        });
        var send = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }));
        var outgoingId = send.GetProperty("outgoingId").GetGuid();
        await MakeDue(outgoingId);
        await Dispatcher.RunOnceAsync(default);
        var rfcId = (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId))).RfcMessageId.Trim('<', '>');
        var labels = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                     join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                     join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                     join ml in db.MessageLabels.IgnoreQueryFilters() on m.Id equals ml.MessageId
                                     where u.PrimaryEmail == "priya@acme.test" && m.RfcMessageId == rfcId
                                     select ml.LabelId).ToListAsync());
        labels.Should().Contain(label);

        // Someone else's label id is ignored.
        using var tomas = await Client("tomas@acme.test");
        var other = await SaveDraft(tomas, new { to = new[] { new { name = (string?)null, address = "priya@acme.test" } }, subject = subject + " 2", html = "<p>x</p>", saveSentLabelId = label });
        (await Data(await tomas.GetAsync($"/api/v1/mail/drafts/{other}"))).GetProperty("state").GetProperty("saveSentLabelId").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Resend_makes_a_copy_with_the_same_recipients_and_only_for_my_own_mail()
    {
        using var priya = await Client("priya@acme.test");
        var subject = "Gửi lại " + Guid.NewGuid().ToString("N")[..8];
        var draftId = await SaveDraft(priya, new
        {
            to = new[] { new { name = (string?)"Tomáš", address = "tomas@acme.test" } },
            cc = new[] { new { name = (string?)null, address = "partner1@partner.test" } },
            bcc = new[] { new { name = (string?)null, address = "amara@acme.test" } },
            subject,
            html = "<p>Nội dung <b>quan trọng</b></p>",
        });
        var send = await Data(await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }));
        var outgoingId = send.GetProperty("outgoingId").GetGuid();
        await MakeDue(outgoingId);
        await Dispatcher.RunOnceAsync(default);
        var rfcId = (await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId))).RfcMessageId.Trim('<', '>');
        var sentId = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                     join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                     join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                     where u.PrimaryEmail == "priya@acme.test" && m.RfcMessageId == rfcId
                                     select m.Id).SingleAsync());

        var copy = await Data(await priya.GetAsync($"/api/v1/mail/compose/from-message/{sentId}?mode=resend"));
        copy.GetProperty("subject").GetString().Should().Be(subject, "no Fwd: or Re:");
        copy.GetProperty("to")[0].GetProperty("address").GetString().Should().Be("tomas@acme.test");
        copy.GetProperty("cc")[0].GetProperty("address").GetString().Should().Be("partner1@partner.test");
        copy.GetProperty("bcc")[0].GetProperty("address").GetString().Should().Be("amara@acme.test", "the Sent copy keeps Bcc");
        copy.GetProperty("html").GetString().Should().Contain("quan trọng");
        copy.GetProperty("mode").GetString().Should().Be("new");

        // A received message cannot be "resent" as if it were mine.
        using var tomas = await Client("tomas@acme.test");
        var received = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                       join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                                       join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                                       where u.PrimaryEmail == "tomas@acme.test" && m.RfcMessageId == rfcId
                                       select m.Id).SingleAsync());
        var refused = await tomas.GetAsync($"/api/v1/mail/compose/from-message/{received}?mode=resend");
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("resend_not_mine");
    }

    [Fact]
    public async Task A_persons_templates_are_bounded_in_total_size()
    {
        // BUG-375: 200 templates of 2 MB each were 400 million characters, all of them in every answer of the template list.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "tuan@bluemail.test").Select(u => u.TenantId).SingleAsync();
        }

        var email = "tpl-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var max = SaveTemplateHandler.MaxTotalChars;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var user = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == email).Select(u => u.Id).SingleAsync();
            var html = "<p>" + new string('t', 1_000_000) + "</p>";
            for (var i = 0; i < max / html.Length; i++)
            {
                db.Templates.Add(new MailTemplate { TenantId = tenant, UserId = user, Name = "big-" + i, Subject = "s", Html = html });
            }

            await db.SaveChangesAsync();
        }

        var more = await api.PostAsJsonAsync("/api/v1/mail/templates", new { name = "one more", subject = "s", html = "<p>" + new string('m', 1_100_000) + "</p>" });
        more.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await more.Content.ReadAsStringAsync()).Should().Contain("templates_too_large");
        (await api.PostAsJsonAsync("/api/v1/mail/templates", new { name = "small", subject = "s", html = "<p>x</p>" })).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_persons_signatures_are_bounded_in_total_size()
    {
        // BUG-378: 100 signatures of 100 KB each were sent whole by every answer of the signature list.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "tuan@bluemail.test").Select(u => u.TenantId).SingleAsync();
        }

        var email = "sig-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var user = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == email).Select(u => u.Id).SingleAsync();
            var html = "<p>" + new string('s', SaveSignatureHandler.MaxTotalChars / 20 - 17) + "</p>";
            for (var i = 0; i < 20; i++)
            {
                db.Signatures.Add(new Signature { TenantId = tenant, UserId = user, Name = "big-" + i, Html = html });
            }

            await db.SaveChangesAsync();
        }

        var more = await api.PostAsJsonAsync("/api/v1/mail/signatures", new { name = "one more", html = "<p>" + new string('m', 5000) + "</p>", isDefaultNew = false, isDefaultReply = false });
        more.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await more.Content.ReadAsStringAsync()).Should().Contain("signatures_too_large");
        (await api.PostAsJsonAsync("/api/v1/mail/signatures", new { name = "small", html = "<p>x</p>", isDefaultNew = false, isDefaultReply = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Signatures_and_templates_are_bounded_per_person()
    {
        // BUG-219: each may hold 100 KB / 2 MB of HTML, and there was no limit on how many; one account could fill the database.
        var tag = "cap-" + Guid.NewGuid().ToString("N")[..8];
        Guid user, tenant;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var u = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == "tuan@bluemail.test");
            (user, tenant) = (u.Id, u.TenantId);
            var haveSig = await db.Signatures.IgnoreQueryFilters().CountAsync(x => x.UserId == user && x.DeletedAt == null);
            var haveTpl = await db.Templates.IgnoreQueryFilters().CountAsync(x => x.UserId == user && x.DeletedAt == null);
            for (var i = haveSig; i < SaveSignatureHandler.MaxSignatures; i++)
            {
                db.Signatures.Add(new Signature { TenantId = tenant, UserId = user, Name = $"{tag}-{i}", Html = "<p>x</p>" });
            }

            for (var i = haveTpl; i < SaveTemplateHandler.MaxTemplates; i++)
            {
                db.Templates.Add(new MailTemplate { TenantId = tenant, UserId = user, Name = $"{tag}-{i}", Subject = "s", Html = "<p>x</p>" });
            }

            await db.SaveChangesAsync();
        }

        try
        {
            using var api = await Client("tuan@bluemail.test");
            var sig = await api.PostAsJsonAsync("/api/v1/mail/signatures", new { name = tag + "-one-more", html = "<p>x</p>", isDefaultNew = false, isDefaultReply = false });
            sig.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await sig.Content.ReadAsStringAsync()).Should().Contain("too_many_signatures");
            var tpl = await api.PostAsJsonAsync("/api/v1/mail/templates", new { name = tag + "-one-more", subject = "s", html = "<p>x</p>" });
            tpl.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await tpl.Content.ReadAsStringAsync()).Should().Contain("too_many_templates");

            // Changing one that exists still works.
            Guid existing;
            await using (var scope = stack.ApiScope())
            {
                existing = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Signatures.IgnoreQueryFilters()
                    .Where(x => x.UserId == user && x.Name == tag + "-1").Select(x => x.Id).SingleAsync();
            }

            (await api.PostAsJsonAsync("/api/v1/mail/signatures", new { id = existing, name = tag + "-renamed", html = "<p>y</p>", isDefaultNew = false, isDefaultReply = false }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            // Deleting removes the row: nothing is kept, and the freed place can be used again.
            (await api.DeleteAsync($"/api/v1/mail/signatures/{existing}")).StatusCode.Should().Be(HttpStatusCode.OK);
            await using (var scope = stack.ApiScope())
            {
                (await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Signatures.IgnoreQueryFilters().AnyAsync(x => x.Id == existing))
                    .Should().BeFalse();
            }

            (await api.PostAsJsonAsync("/api/v1/mail/signatures", new { name = tag + "-again", html = "<p>x</p>", isDefaultNew = false, isDefaultReply = false }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await using var scope = stack.ApiScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            await db.Signatures.IgnoreQueryFilters().Where(x => x.UserId == user && x.Name.StartsWith(tag)).ExecuteDeleteAsync();
            await db.Templates.IgnoreQueryFilters().Where(x => x.UserId == user && x.Name.StartsWith(tag)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task A_full_mailbox_does_not_send()
    {
        // BUG-220: PROMPT 2.5 checks the quota when sending too; the Sent copy went past it.
        using var priya = await Client("priya@acme.test");
        var draftId = await SaveDraft(priya, new { to = new[] { new { name = (string?)null, address = "partner1@partner.test" } }, subject = "full " + Guid.NewGuid().ToString("N")[..8], html = "<p>x</p>" });
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null
            && db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == "priya@acme.test")).Select(m => new { m.Id, m.QuotaBytes }).FirstAsync());
        try
        {
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.QuotaBytes, 1L)));
            var refused = await priya.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 });
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("mailbox_full");
            var newDraft = await priya.PostAsJsonAsync("/api/v1/mail/drafts", new { state = new { subject = "another", html = "<p>y</p>" } });
            newDraft.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a new draft is a new message");
            (await newDraft.Content.ReadAsStringAsync()).Should().Contain("mailbox_full");
        }
        finally
        {
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.QuotaBytes, mailbox.QuotaBytes)));
        }
    }
}
