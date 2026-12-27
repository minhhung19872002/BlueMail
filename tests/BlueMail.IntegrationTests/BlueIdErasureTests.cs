using System.Net;
using System.Net.Http.Headers;
using System.Text;
using BlueMail.Application.Features.Compliance;
using BlueMail.Domain.Contacts;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>
/// docs/13 B2, contract 7.5/7.5a: a person or tenant BlueID deleted for good loses their data in BlueMail, except what a legal
/// hold keeps (PROMPT: "delete on request unless under legal hold", docs/00 D22).
/// </summary>
[Collection(StackCollection.Name)]
public sealed class BlueIdErasureTests(StackFixture stack)
{
    private async Task<HttpStatusCode> Push(string set)
    {
        using var c = stack.BlueIdApi.CreateClient();
        using var body = new StringContent(set, Encoding.ASCII);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/secevent+jwt");
        return (await c.PostAsync("/blueid/events", body)).StatusCode;
    }

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> read)
    {
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    private static async Task Until(Func<Task<bool>> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!await done())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, what);
            await Task.Delay(250);
        }
    }

    /// <summary>A licensed person who signed in once, with three messages (one under a legal hold), a contact and settings.</summary>
    private async Task<(string Sub, string Tid, Guid Tenant, Guid User, Guid Mailbox, Guid Held)> PersonWithDataAsync()
    {
        var sub = Guid.NewGuid().ToString();
        var tid = Guid.NewGuid().ToString();
        using (var api = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, $"er-{sub[..6]}@acme-bid.test", licenses: ["mail.standard"])))
        {
            (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var (tenant, user) = (BlueIdKeys.Of(tid), BlueIdKeys.Of(sub));
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user).Select(m => m.Id).SingleAsync());
        var ids = new List<Guid>();
        var (ownDone, ownQueued, byAdmin) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
            for (var i = 0; i < 3; i++)
            {
                var raw = new MessageBuilder
                {
                    From = new MailboxAddress(null, "an@doitac.test"), To = [new MailboxAddress(null, $"er-{sub[..6]}@acme-bid.test")],
                    Subject = $"Erasure {i}", MessageId = Guid.NewGuid().ToString("N") + "@doitac.test", TextBody = "personal " + Guid.NewGuid(),
                    Attachments = [new BuilderAttachment { FileName = $"ho-so-rieng-{i}.txt", ContentType = "text/plain", Open = () => new MemoryStream("x"u8.ToArray()) }],
                }.ToBytes();
                var s = new MemoryStream(raw, writable: false);
                var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
                s.Position = 0;
                ids.Add((await store.DeliverAsync(new DeliveryRequest(tenant, s, facts, [new MailboxDelivery(mailbox, [SystemLabels.Inbox])],
                    DateTimeOffset.UtcNow)))[0].MessageId);
            }

            // Their own labels (BUG-230): one on mail that goes, a path "Dự án / Hợp đồng" on the message a hold keeps, one they deleted.
            var own = PgMailStore.SystemAccess(tenant, mailbox);
            var secret = await store.CreateLabelAsync(own, "Kiện tụng riêng", null, "#d32f2f", null);
            var project = await store.CreateLabelAsync(own, "Dự án", null, null, null);
            var contract = await store.CreateLabelAsync(own, "Hợp đồng", project, null, null);
            await store.DeleteLabelAsync(own, await store.CreateLabelAsync(own, "Bỏ đi riêng", null, "#1976d2", null));
            await store.ApplyAsync(own, [ids[1]], new MessageChange { AddLabels = [secret] });
            await store.ApplyAsync(own, [ids[0]], new MessageChange { AddLabels = [contract] });

            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            db.Contacts.Add(new Contact { TenantId = tenant, UserId = user, DisplayName = "Bạn của tôi" });
            var group = new BlueMail.Domain.Identity.Group { Id = Guid.NewGuid(), TenantId = tenant, Email = $"nhom-{user:N}@erase.test", Name = "Nhóm" };
            db.Groups.Add(group);
            db.GroupMembers.Add(new BlueMail.Domain.Identity.GroupMember { Id = Guid.NewGuid(), TenantId = tenant, GroupId = group.Id, UserId = user });
            db.UserSettings.Add(new UserSettings { TenantId = tenant, UserId = user, Settings = "{}", UpdatedAt = DateTimeOffset.UtcNow });
            // What anyone with a link can open: a confidential message they sent and a large file they shared (BUG-213).
            var confidential = new ConfidentialMessage
            {
                Id = Guid.NewGuid(), TenantId = tenant, SenderUserId = user, RfcMessageId = Guid.NewGuid().ToString("N") + "@t", Subject = "riêng",
                FromAddress = $"er-{sub[..6]}@acme-bid.test", BlobSha256 = new byte[32], ExpiresAt = DateTimeOffset.UtcNow.AddDays(365),
            };
            db.ConfidentialMessages.Add(confidential);
            db.ConfidentialRecipients.Add(new ConfidentialRecipient
            {
                Id = Guid.NewGuid(), TenantId = tenant, ConfidentialMessageId = confidential.Id, Address = "an@doitac.test", TokenHash = Guid.NewGuid().ToString("N"),
            });
            var upload = new Upload { Id = Guid.NewGuid(), TenantId = tenant, UserId = user, FileName = "hop-dong.pdf", Length = 1, Offset = 1, ExpiresAt = DateTimeOffset.UtcNow.AddDays(31) };
            db.Uploads.Add(upload);
            db.LargeAttachments.Add(new LargeAttachment
            {
                Id = Guid.NewGuid(), TenantId = tenant, UserId = user, ObjectKey = $"{tenant:N}/uploads/{upload.Id:N}", FileName = "hop-dong.pdf", Size = 1,
                Sha256 = new byte[32], TokenHash = Guid.NewGuid().ToString("N"), ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            });
            // Their own exports, and an administrator's offboarding export of them (BUG-276).
            db.DataExports.AddRange(
                new BlueMail.Domain.Compliance.DataExport
                {
                    Id = ownDone, TenantId = tenant, Kind = BlueMail.Domain.Compliance.ExportKind.UserData, RequestedBy = user, SubjectUserId = user,
                    Status = BlueMail.Domain.Compliance.JobStatus.Done, Chunks = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
                },
                new BlueMail.Domain.Compliance.DataExport
                {
                    Id = ownQueued, TenantId = tenant, Kind = BlueMail.Domain.Compliance.ExportKind.UserData, RequestedBy = user, SubjectUserId = user,
                    // Being built elsewhere: a queued one was at times built by the test host's own worker before the erasure.
                    Status = BlueMail.Domain.Compliance.JobStatus.Running, LockedUntil = DateTimeOffset.UtcNow.AddHours(1), CreatedAt = DateTimeOffset.UtcNow,
                },
                new BlueMail.Domain.Compliance.DataExport
                {
                    Id = byAdmin, TenantId = tenant, Kind = BlueMail.Domain.Compliance.ExportKind.UserData, RequestedBy = Guid.NewGuid(), SubjectUserId = user,
                    Status = BlueMail.Domain.Compliance.JobStatus.Done, Chunks = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
                });
            // Rows of the mailbox that name other people (BUG-226).
            db.TrustedImageSenders.Add(new TrustedImageSender { TenantId = tenant, MailboxId = mailbox, Address = "an@doitac.test" });
            db.InviteMessages.Add(new InviteMessage { Id = Guid.NewGuid(), TenantId = tenant, MailboxId = mailbox, MessageId = ids[1], Uid = "hop@doitac.test", Method = "REQUEST" });
            // A meeting of theirs that booked a room (BUG-227).
            var room = new BlueMail.Domain.Calendar.Room { Id = Guid.NewGuid(), TenantId = tenant, Name = "Phòng A", Email = $"phong-{user:N}@acme-bid.test" };
            db.Rooms.Add(room);
            var meeting = new BlueMail.Domain.Calendar.CalendarItem
            {
                Id = Guid.NewGuid(), TenantId = tenant, UserId = user, Uid = Guid.NewGuid().ToString("N"), Summary = "Họp", IsOrganizer = true,
                StartAt = DateTimeOffset.UtcNow.AddDays(3), EndAt = DateTimeOffset.UtcNow.AddDays(3).AddHours(1),
            };
            db.CalendarItems.Add(meeting);
            db.RoomBookings.Add(new BlueMail.Domain.Calendar.RoomBooking { TenantId = tenant, RoomId = room.Id, EventId = meeting.Id, StartAt = meeting.StartAt, EndAt = meeting.EndAt });
            // Spam models learned from their mail and from the organisation's (BUG-229).
            foreach (var (bayesScope, id) in new[] { ((short)BlueMail.Antispam.BayesScope.User, user), ((short)BlueMail.Antispam.BayesScope.Tenant, tenant) })
            {
                db.BayesTokens.Add(new BayesToken { Scope = bayesScope, ScopeId = id, Token = BlueMail.Antispam.Tokenizer.Id("hopdongrieng"), Spam = 0, Ham = 1 });
                db.BayesTotals.Add(new BayesTotal { Scope = bayesScope, ScopeId = id, SpamMessages = 0, HamMessages = 1 });
            }

            await db.SaveChangesAsync();
            // A hold on one message (as compliance.f_recompute_hold_counts would set it).
            await db.Database.ExecuteSqlAsync($"UPDATE mail.messages SET legal_hold_count = 1 WHERE tenant_id = {tenant} AND id = {ids[0]}");
            // What a read receipt request, an address group, voting buttons and IMAP keywords leave on a message.
            await db.Database.ExecuteSqlAsync($"""
                UPDATE mail.messages SET mdn_to = 'an@doitac.test', to_group = 'Nhóm kín', cc_group = 'Nhóm kín', voting_options = ARRAY['Đồng ý'], keywords = ARRAY['kiện']
                WHERE tenant_id = {tenant} AND mailbox_id = {mailbox}
                """);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE identity.users SET given_name = 'Sofia', family_name = 'Rossi', hour_cycle = 'h23', week_start = 1, manager_sub = 'someone' WHERE id = {user}
                """);
        }

        return (sub, tid, tenant, user, mailbox, ids[0]);
    }

    [Fact]
    public async Task A_person_deleted_for_good_loses_their_data_except_what_a_legal_hold_keeps()
    {
        var (sub, tid, tenant, user, mailbox, held) = await PersonWithDataAsync();

        // Colleagues shared their calendar and contacts with the person: that names the person too (BUG-1037).
        var colleague = Guid.NewGuid();
        await Db(async db =>
        {
            db.CalendarShares.Add(new BlueMail.Domain.Calendar.CalendarShare { TenantId = tenant, OwnerUserId = colleague, GranteeUserId = user });
            db.ContactShares.Add(new BlueMail.Domain.Contacts.ContactShare { TenantId = tenant, OwnerUserId = colleague, GranteeUserId = user });
            return await db.SaveChangesAsync();
        });

        // A soft delete (restorable for 30 days) only revokes: the data stays.
        (await Push(stack.BlueId.Set("user.deleted", "user", sub, tid, new { restoreUntil = "2027-01-05T00:00:00Z", permanent = false })))
            .Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Contacts.IgnoreQueryFilters().CountAsync(c => c.UserId == user))).Should().Be(1);

        (await Push(stack.BlueId.Set("user.deleted", "user", sub, tid, new { permanent = true }))).Should().Be(HttpStatusCode.Accepted);
        await Until(() => Db(db => db.Contacts.IgnoreQueryFilters().AllAsync(c => c.UserId != user)), "the erasure runs as a background job");
        await Until(() => Db(db => db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == user && u.Status == UserStatus.Deleted && u.DisplayName == "")),
            "the person's row keeps only its keys");
        var row = await Db(db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Id == user));
        new object?[] { row.GivenName, row.FamilyName, row.HourCycle, row.WeekStart, row.ManagerSub }.Should().OnlyContain(v => v == null, "nothing describes the person");

        var messages = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.TenantId == tenant && m.MailboxId == mailbox)
            .Select(m => new { m.Id, m.DeletedAt, m.ExpungedAt }).ToListAsync());
        messages.Should().HaveCount(3).And.OnlyContain(m => m.DeletedAt != null, "nothing stays visible");
        messages.Single(m => m.Id == held).ExpungedAt.Should().BeNull("the legal hold keeps it");
        messages.Where(m => m.Id != held).Should().OnlyContain(m => m.ExpungedAt != null);
        // Deleted for good is gone from the database too, not only from S3 (BUG-226): what is left serves IMAP and sync only.
        var gone = messages.Where(m => m.Id != held).Select(m => m.Id).ToList();
        var left = await Db(db => db.Database.SqlQuery<string>($"""
            SELECT concat_ws('|', subject, normalized_subject, from_addr, snippet, search_vector::text, to_addrs::text, mime_structure::text,
                mdn_to, to_group, cc_group, voting_options::text, CASE WHEN cardinality(keywords) > 0 THEN keywords::text END) AS "Value"
            FROM mail.messages WHERE tenant_id = {tenant} AND id = ANY({gone.ToArray()})
            """).ToListAsync());
        left.Should().HaveCount(2).And.OnlyContain(v => v == "[]|{}", "no subject, sender, snippet, words or file names stay");
        (await Db(db => db.Attachments.IgnoreQueryFilters().CountAsync(a => gone.Contains(a.MessageId)))).Should().Be(0, "attachment rows name the files");
        (await Db(db => db.Attachments.IgnoreQueryFilters().CountAsync(a => a.MessageId == held))).Should().Be(1, "the held message keeps everything");
        (await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == held).Select(m => m.Subject).SingleAsync())).Should().Be("Erasure 0");
        (await Db(db => db.Threads.IgnoreQueryFilters().Where(t => t.MailboxId == mailbox && t.NormalizedSubject != null)
            .Select(t => t.NormalizedSubject).ToListAsync())).Should().HaveCount(1, "only the held message's thread keeps a subject");
        (await Db(db => db.TrustedImageSenders.IgnoreQueryFilters().CountAsync(t => t.MailboxId == mailbox))).Should().Be(0);
        (await Db(db => db.RoomBookings.IgnoreQueryFilters().CountAsync(b => b.TenantId == tenant))).Should().Be(0, "their meetings give the rooms back (BUG-227)");
        (await Db(db => db.InviteMessages.IgnoreQueryFilters().CountAsync(t => t.MailboxId == mailbox))).Should().Be(0);
        (await Db(db => db.BayesTokens.CountAsync(t => t.ScopeId == user))).Should().Be(0, "their own spam model was learned from their mail (BUG-229)");
        (await Db(db => db.BayesTotals.CountAsync(t => t.ScopeId == user))).Should().Be(0);
        (await Db(db => db.BayesTokens.CountAsync(t => t.ScopeId == tenant))).Should().Be(1, "the organisation's model stays while the organisation does");
        var labels = await Db(db => db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == mailbox && l.SystemKey == null)
            .Select(l => new { l.Name, l.ColorBg, Deleted = l.DeletedAt != null }).ToListAsync());
        labels.Should().HaveCount(4).And.OnlyContain(l => l.Deleted && l.Name == "" && l.ColorBg == null,
            "their labels go, those of the message a hold keeps too (expunging took them off it), and a deleted label keeps no name (BUG-230)");
        (await Db(db => db.UserSettings.IgnoreQueryFilters().CountAsync(s => s.UserId == user))).Should().Be(0);
        (await Db(db => db.CalendarShares.IgnoreQueryFilters().CountAsync(s => s.OwnerUserId == colleague))).Should().Be(0);
        (await Db(db => db.ContactShares.IgnoreQueryFilters().CountAsync(s => s.OwnerUserId == colleague))).Should().Be(0);
        (await Db(db => db.GroupMembers.IgnoreQueryFilters().CountAsync(g => g.UserId == user))).Should().Be(0, "out of every group (D40)");
        (await Db(db => db.ConfidentialMessages.IgnoreQueryFilters().CountAsync(c => c.SenderUserId == user))).Should().Be(0, "their confidential links open nothing (BUG-213)");
        (await Db(db => db.LargeAttachments.IgnoreQueryFilters().CountAsync(l => l.UserId == user))).Should().Be(0, "their shared files are not served any more");
        (await Db(db => db.Uploads.IgnoreQueryFilters().Where(u => u.UserId == user).AllAsync(u => u.ExpiresAt <= DateTimeOffset.UtcNow)))
            .Should().BeTrue("their uploaded files go with the next collection of expired uploads");
        var exports = await Db(db => db.DataExports.IgnoreQueryFilters().Where(e => e.SubjectUserId == user).ToListAsync());
        exports.Single(e => e.RequestedBy == user && e.Chunks > 0).ExpiresAt.Should()
            .BeOnOrBefore(DateTimeOffset.UtcNow, "a copy of their mailbox goes with the next collection of expired exports");
        exports.Single(e => e.RequestedBy == user && e.Chunks == 0).Status.Should().Be(BlueMail.Domain.Compliance.JobStatus.Cancelled);
        exports.Single(e => e.RequestedBy != user).ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow.AddDays(6), "an administrator's offboarding export stays theirs");
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox).Select(m => m.LockReason).SingleAsync()))
            .Should().Be(PersonalDataEraser.Erased);

        // Once more (BlueID sends events at least once): nothing else to do.
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var again = await scope.ServiceProvider.GetRequiredService<PersonalDataEraser>().EraseUserAsync(tenant, user, default);
        again.Should().Be(new ErasureResult(0, 1, 0));
    }

    [Fact]
    public async Task A_mailbox_that_fails_keeps_nobody_elses_data_when_a_tenant_goes()
    {
        // BUG-513: the erasure stopped there at every try and, after the last one, everyone after that person kept their data for ever.
        var (_, tid, tenant, user, mailbox, _) = await PersonWithDataAsync();
        var others = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            others.Add(BlueIdKeys.Of((await stack.SignInNewPersonAsync(Guid.Parse(tid), $"er{i}-{tid[..6]}@acme-bid.test")).ToString()));
        }

        Task<List<Guid>> Erased() => Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == tenant && m.LockReason == PersonalDataEraser.Erased).Select(m => m.OwnerId).ToListAsync());
        async Task Erase()
        {
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<PersonalDataEraser>().EraseTenantAsync(tenant, default);
        }

        await using (await stack.RefuseWritesAsync(mailbox))
        {
            await FluentActions.Awaiting(Erase).Should().ThrowAsync<Exception>("the job tries again");
            (await Erased()).Should().BeEquivalentTo(others);
        }

        await Erase();
        (await Erased()).Should().BeEquivalentTo([.. others, user]);
    }

    [Fact]
    public async Task A_deleted_tenant_stays_out_and_its_data_goes()
    {
        var (_, tid, tenant, user, mailbox, held) = await PersonWithDataAsync();
        (await Push(stack.BlueId.Set("tenant.deleted", "tenant", tid, tid, new { deletedAt = DateTimeOffset.UtcNow }))).Should().Be(HttpStatusCode.Accepted);
        var row = await Db(db => db.Tenants.IgnoreQueryFilters().SingleAsync(t => t.Id == tenant));
        row.Status.Should().Be(TenantStatus.Suspended);
        row.DeletedAt.Should().NotBeNull();

        await Until(() => Db(db => db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == user && u.Status == UserStatus.Deleted)), "the tenant's people are erased");
        await Until(async () => await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.TenantId == tenant && m.MailboxId == mailbox && m.ExpungedAt == null)) == 1,
            "only the held message stays");
        (await Db(db => db.Messages.IgnoreQueryFilters().AnyAsync(m => m.Id == held && m.ExpungedAt == null))).Should().BeTrue();
        await Until(async () => await Db(db => db.BayesTokens.CountAsync(t => t.ScopeId == tenant || t.ScopeId == user)) == 0
            && await Db(db => db.BayesTotals.CountAsync(t => t.ScopeId == tenant || t.ScopeId == user)) == 0, "the spam models learned from its mail go (BUG-229)");

        // tenant.deleted is final: a late tenant.resumed does not bring it back.
        (await Push(stack.BlueId.Set("tenant.resumed", "tenant", tid, tid, new { }))).Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant).Select(t => t.Status).SingleAsync())).Should().Be(TenantStatus.Suspended);
    }
}
