using System.Text;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;

namespace BlueMail.IntegrationTests;

/// <summary>IMailStore.DeliverAsync against real PostgreSQL, Valkey and Garage S3 (PROMPT 2.5).</summary>
[Collection(StackCollection.Name)]
public class MailDeliveryTests(StackFixture stack)
{
    private async Task<(Guid Tenant, Guid Mailbox)> MailboxOf(string email)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == email);
        var mb = await db.Mailboxes.IgnoreQueryFilters().SingleAsync(m => m.OwnerId == user.Id);
        return (user.TenantId, mb.Id);
    }

    private static MemoryStream Raw(string text) => new(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\r\n")));

    private Task<IReadOnlyList<DeliveredMessage>> Deliver(Guid tenant, Stream raw, params MailboxDelivery[] targets) => DeliverAt(DateTimeOffset.UtcNow, tenant, raw, targets);

    private async Task<IReadOnlyList<DeliveredMessage>> DeliverAt(DateTimeOffset at, Guid tenant, Stream raw, params MailboxDelivery[] targets)
    {
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        raw.Position = 0;
        var facts = MessageFacts.Extract(MimeMessage.Parse(raw), raw);
        raw.Position = 0;
        return await store.DeliverAsync(new DeliveryRequest(tenant, raw, facts, targets, at));
    }

    private async Task<T> Scalar<T>(string sql, params (string, object)[] ps)
    {
        await using var c = new NpgsqlConnection(stack.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    [Theory]
    [InlineData("subject", 3999)]
    [InlineData("subject", 997)]
    [InlineData("from", 399)]
    [InlineData("han", 0)]
    [InlineData("id", 0)]
    [InlineData("reply", 0)]
    public async Task Long_headers_in_any_script_are_delivered(string field, int before)
    {
        // Half an emoji at the cut is no text to PostgreSQL, and an index entry has at most 2704 bytes: 998 Han characters have 2994.
        var (tenant, mailbox) = await MailboxOf("hoa@bluemail.test");
        var random = new Random(7);
        var han = string.Concat(Enumerable.Range(0, 990).Select(_ => (char)random.Next(0x4E00, 0x9FFF)));
        var emoji = new string('x', before) + "\U0001F600 end";
        var subject = field switch { "subject" => emoji, "han" => han, _ => "s" };
        var name = field == "from" ? emoji : "X";
        var id = field == "id" ? han : Guid.NewGuid().ToString();
        var reply = field == "reply" ? $"In-Reply-To: <{han}@t>\nReferences: <{han}1@t> <{han}@t>\n" : "";
        var raw = Raw($"From: \"{name}\" <x@doitac.test>\nTo: hoa@bluemail.test\nSubject: {subject}\nMessage-ID: <{id}@t>\n{reply}\nbody\n");
        (await Deliver(tenant, raw, new MailboxDelivery(mailbox, [SystemLabels.Inbox]))).Should().ContainSingle();
    }

    [Fact]
    public async Task A_message_with_every_value_too_long_and_a_deeply_nested_file_is_stored()
    {
        // A value longer than its column fails the delivery, and the sender is told to try again for days. The path of a file in the
        // 33rd multipart or deeper was such a value (BUG-493).
        var (tenant, mailbox) = await MailboxOf("tuan@bluemail.test");
        static string Long(int n = 5000) => new('q', n);
        var id = Guid.NewGuid().ToString("N");
        var sb = new StringBuilder($"From: \"{Long()}\" <{Long()}@{Long()}.test>\r\nTo: {Long()}: x@y.test;\r\nSubject: {Long(20_000)}\r\nMessage-ID: <{id}{Long()}@x.test>\r\n" +
                                   $"In-Reply-To: <{Long()}@x.test>\r\nReferences: <{Long()}@x.test> <b@{Long()}>\r\nList-Id: <{Long()}>\r\nList-Unsubscribe: <https://a.test/{Long()}>\r\n" +
                                   $"X-Message-Flag: {Long()}\r\nSensitivity: {Long()}\r\nImportance: {Long()}\r\nDisposition-Notification-To: <{Long()}@x.test>\r\n" +
                                   $"X-BlueMail-Voting: {Long()};{Long()}\r\nMIME-Version: 1.0\r\n");
        const int depth = 45;
        for (var i = 0; i < depth; i++)
        {
            sb.Append($"Content-Type: multipart/mixed; boundary=\"b{i:00}x\"\r\n\r\n--b{i:00}x\r\n");
        }

        sb.Append($"Content-Type: application/{Long()}; name=\"{Long()}.bin\"\r\nContent-Disposition: attachment\r\nContent-ID: <{Long()}@x>\r\nContent-Transfer-Encoding: base64\r\n\r\nAQID\r\n");
        for (var i = depth - 1; i >= 0; i--)
        {
            sb.Append($"--b{i:00}x--\r\n");
        }

        var stored = (await Deliver(tenant, new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString())), new MailboxDelivery(mailbox, [SystemLabels.Inbox]))).Single();
        (await Scalar<string>("SELECT part_path FROM mail.attachments WHERE message_id = @m", ("m", stored.MessageId))).Should().Be(string.Join('.', Enumerable.Repeat("1", depth)));
    }

    [Fact]
    public async Task Content_is_encrypted_on_s3_and_reads_back_whole_and_by_range()
    {
        var (tenant, mailbox) = await MailboxOf("hoa@bluemail.test");
        var big = new string('a', 70_000) + "MARKER" + new string('b', 70_000); // spans three 64 KiB chunks
        var raw = Raw($"From: x@doitac.test\nTo: hoa@bluemail.test\nSubject: s3 {Guid.NewGuid()}\nMessage-ID: <{Guid.NewGuid()}@t>\n\n{big}\n");
        var plain = raw.ToArray();
        await Deliver(tenant, raw, new MailboxDelivery(mailbox, [SystemLabels.Inbox]));

        await using var scope = stack.ApiScope();
        var blobs = scope.ServiceProvider.GetRequiredService<BlobStore>();
        var s3 = scope.ServiceProvider.GetRequiredService<Amazon.S3.IAmazonS3>();
        var sha = System.Security.Cryptography.SHA256.HashData(plain);

        using (var obj = await s3.GetObjectAsync(BlobStore.Bucket, BlobStore.ObjectKey(tenant, sha)))
        using (var ms = new MemoryStream())
        {
            await obj.ResponseStream.CopyToAsync(ms);
            Encoding.ASCII.GetString(ms.ToArray()).Should().NotContain("MARKER", "the stored object is ciphertext");
            ms.Length.Should().Be(ChunkedAead.CiphertextLength(plain.Length));
        }

        var whole = new MemoryStream();
        await blobs.ReadAsync(tenant, sha, whole);
        whole.ToArray().Should().Equal(plain);

        var offset = Encoding.ASCII.GetString(plain).IndexOf("MARKER", StringComparison.Ordinal);
        var part = new MemoryStream();
        await blobs.ReadAsync(tenant, sha, part, offset - 3, 12);
        Encoding.ASCII.GetString(part.ToArray()).Should().Be("aaaMARKERbbb");

        // Another tenant's key cannot open it (AAD binds the tenant id; the key differs as well).
        var (otherTenant, _) = await MailboxOf("olivia@acme.test");
        var act = () => blobs.ReadAsync(otherTenant, sha, new MemoryStream());
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task A_storage_response_that_breaks_off_is_read_again_from_where_it_stopped()
    {
        // BUG-078: Garage closed a connection in the middle of a response while Outlook fetched 1,244 messages; the
        // IMAP session died. Reads go again, from the first byte not yet written, so nothing is lost or doubled.
        var (tenant, mailbox) = await MailboxOf("hoa@bluemail.test");
        var big = new string('c', 70_000) + "MIDDLE" + new string('d', 70_000);
        var raw = Raw($"From: x@doitac.test\nTo: hoa@bluemail.test\nSubject: s3 break {Guid.NewGuid()}\nMessage-ID: <{Guid.NewGuid()}@t>\n\n{big}\n");
        var plain = raw.ToArray();
        await Deliver(tenant, raw, new MailboxDelivery(mailbox, [SystemLabels.Inbox]));
        var sha = System.Security.Cryptography.SHA256.HashData(plain);

        await using var scope = stack.ApiScope();
        var s3 = scope.ServiceProvider.GetRequiredService<Amazon.S3.IAmazonS3>();
        var keys = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Security.TenantKeyProvider>();

        // The header read breaks before any byte, the body read after 70,000 bytes (inside the second chunk).
        var flaky = BreakingS3.Wrap(s3, 0, 70_000);
        var whole = new MemoryStream();
        await new BlobStore(flaky, keys).ReadAsync(tenant, sha, whole);
        whole.ToArray().Should().Equal(plain);

        var offset = Encoding.ASCII.GetString(plain).IndexOf("MIDDLE", StringComparison.Ordinal);
        var part = new MemoryStream();
        await new BlobStore(BreakingS3.Wrap(s3, 100_000, 3), keys).ReadAsync(tenant, sha, part, offset - 2, 10);
        Encoding.ASCII.GetString(part.ToArray()).Should().Be("ccMIDDLEdd");

        // A store that keeps failing is reported, not retried for ever.
        var broken = BreakingS3.Wrap(s3, Enumerable.Repeat(0, BlobStore.ReadAttempts).ToArray());
        var act = () => new BlobStore(broken, keys).ReadAsync(tenant, sha, new MemoryStream());
        await act.Should().ThrowAsync<HttpIOException>();
    }

    /// <summary>S3 client whose n-th GetObject response stream ends after the given number of bytes.</summary>
    public class BreakingS3 : System.Reflection.DispatchProxy
    {
        private Amazon.S3.IAmazonS3 _inner = null!;
        private Queue<int> _breakAfter = new();

        public static Amazon.S3.IAmazonS3 Wrap(Amazon.S3.IAmazonS3 inner, params int[] breakAfter)
        {
            var proxy = Create<Amazon.S3.IAmazonS3, BreakingS3>();
            var self = (BreakingS3)(object)proxy;
            self._inner = inner;
            self._breakAfter = new Queue<int>(breakAfter);
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            var result = method!.Invoke(_inner, args);
            if (method.Name == nameof(Amazon.S3.IAmazonS3.GetObjectAsync) && result is Task<Amazon.S3.Model.GetObjectResponse> task
                && _breakAfter.TryDequeue(out var limit))
            {
                return Break(task, limit);
            }

            return result;
        }

        private static async Task<Amazon.S3.Model.GetObjectResponse> Break(Task<Amazon.S3.Model.GetObjectResponse> task, int limit)
        {
            var response = await task;
            response.ResponseStream = new EndsEarly(response.ResponseStream, limit);
            return response;
        }

        private sealed class EndsEarly(Stream inner, int limit) : Stream
        {
            private int _left = limit;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_left == 0)
                {
                    throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely (test).");
                }

                var n = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, _left)], cancellationToken);
                _left -= n;
                return n;
            }

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }

    [Fact]
    public async Task Same_message_to_many_mailboxes_is_stored_once_and_threads_by_references()
    {
        var (tenant, minh) = await MailboxOf("minh@bluemail.test");
        var (_, tuan) = await MailboxOf("tuan@bluemail.test");
        var id = Guid.NewGuid().ToString("N");
        var first = Raw($"From: a@doitac.test\nTo: minh@bluemail.test\nSubject: Báo giá {id}\nMessage-ID: <{id}@doitac.test>\n\nxin chào\n");
        var d1 = await Deliver(tenant, first, new MailboxDelivery(minh, [SystemLabels.Inbox]), new MailboxDelivery(tuan, [SystemLabels.Inbox]));
        d1.Should().HaveCount(2);
        (await Scalar<long>("select count(*) from mail.blobs where sha256 = (select blob_sha256 from mail.messages where id = @m)", ("m", d1[0].MessageId)))
            .Should().Be(1);

        // A reply referencing the first joins its thread; a different subject does not matter.
        var reply = Raw($"From: b@doitac.test\nTo: minh@bluemail.test\nSubject: other words\nMessage-ID: <r{id}@doitac.test>\nIn-Reply-To: <{id}@doitac.test>\nReferences: <{id}@doitac.test>\n\nok\n");
        var d2 = await Deliver(tenant, reply, new MailboxDelivery(minh, [SystemLabels.Inbox]));
        d2[0].ThreadId.Should().Be(d1.Single(x => x.MailboxId == minh).ThreadId);

        // Without headers, "Re:/TL:" + the same normalized subject within the window joins too, from a domain already in it.
        var bySubject = Raw($"From: c@doitac.test\nTo: minh@bluemail.test\nSubject: TL: Re: Báo giá {id}\nMessage-ID: <s{id}@doitac.test>\n\nok\n");
        var d3 = await Deliver(tenant, bySubject, new MailboxDelivery(minh, [SystemLabels.Inbox]));
        d3[0].ThreadId.Should().Be(d2[0].ThreadId);
        // A colleague of the mailbox (its own domain is in the conversation: the mail came to it) does.
        var colleague = Raw($"From: tuan@bluemail.test\nTo: minh@bluemail.test\nSubject: Re: Báo giá {id}\nMessage-ID: <t{id}@bluemail.test>\n\nseen\n");
        (await Deliver(tenant, colleague, new MailboxDelivery(minh, [SystemLabels.Inbox])))[0].ThreadId.Should().Be(d2[0].ThreadId);
        // BUG-343: a stranger's "Re:" with the same subject does not join the conversation with the supplier.
        var stranger = Raw($"From: billing@lookalike.test\nTo: minh@bluemail.test\nSubject: Re: Báo giá {id}\nMessage-ID: <x{id}@lookalike.test>\n\npay here\n");
        (await Deliver(tenant, stranger, new MailboxDelivery(minh, [SystemLabels.Inbox])))[0].ThreadId.Should().NotBe(d2[0].ThreadId);

        // A new message with the same subject but no prefix starts a new conversation.
        var fresh = Raw($"From: c@doitac.test\nTo: minh@bluemail.test\nSubject: Báo giá {id}\nMessage-ID: <n{id}@doitac.test>\n\nnew\n");
        var d4 = await Deliver(tenant, fresh, new MailboxDelivery(minh, [SystemLabels.Inbox]));
        d4[0].ThreadId.Should().NotBe(d2[0].ThreadId);
    }

    [Theory]
    [InlineData("In-Reply-To: <{0}>")]
    [InlineData("References: <other@t> <{0}>")]
    public async Task An_answer_that_comes_before_its_message_is_in_the_same_conversation(string header)
    {
        var (tenant, mailbox) = await MailboxOf("hoa@bluemail.test");
        var (_, other) = await MailboxOf("lan@bluemail.test");
        var id = Guid.NewGuid() + "@doitac.test";
        MemoryStream Answer() => Raw($"From: b@doitac.test\nTo: hoa@bluemail.test\nSubject: Answer {id}\nMessage-ID: <{Guid.NewGuid()}@doitac.test>\n{string.Format(System.Globalization.CultureInfo.InvariantCulture, header, id)}\n\nyes\n");
        var elsewhere = (await Deliver(tenant, Answer(), new MailboxDelivery(other, [SystemLabels.Inbox])))[0].ThreadId;
        var answer = (await Deliver(tenant, Answer(), new MailboxDelivery(mailbox, [SystemLabels.Inbox])))[0].ThreadId;
        var asked = Raw($"From: a@doitac.test\nTo: hoa@bluemail.test\nSubject: Question {id}\nMessage-ID: <{id}>\n\nmay I?\n");
        var first = (await Deliver(tenant, asked, new MailboxDelivery(mailbox, [SystemLabels.Inbox])))[0].ThreadId;
        first.Should().Be(answer).And.NotBe(elsewhere);
    }

    [Fact]
    public async Task Questions_asked_all_the_time_read_their_index_not_the_whole_mailbox()
    {
        // BUG-1035: a condition that no longer reads as the index's own is answered all the same, only slowly.
        // Which index a small table is read by says nothing: here the one asked about is the only one there is.
        async Task<string> Plan(string index, string sql, params (string, object)[] ps)
        {
            await using var c = new NpgsqlConnection(stack.ConnectionString);
            await c.OpenAsync();
            string definition;
            await using (var ask = new NpgsqlCommand("SELECT pg_get_indexdef(('mail.' || @i)::regclass)", c))
            {
                ask.Parameters.AddWithValue("i", index);
                definition = (string)(await ask.ExecuteScalarAsync())!;
            }

            await using (var make = new NpgsqlCommand("CREATE TEMP TABLE plan_messages (LIKE mail.messages); SET enable_seqscan = off; "
                + definition.Replace("ON ONLY mail.messages", "ON plan_messages", StringComparison.Ordinal).Replace(index, "plan_index", StringComparison.Ordinal), c))
            {
                await make.ExecuteNonQueryAsync();
            }

            await using var cmd = new NpgsqlCommand("EXPLAIN (VERBOSE) " + sql.Replace("mail.messages", "plan_messages", StringComparison.Ordinal), c);
            foreach (var (n, v) in ps)
            {
                cmd.Parameters.AddWithValue(n, v);
            }

            var lines = new List<string>();
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                lines.Add(rd.GetString(0));
            }

            return string.Join('\n', lines);
        }

        (await Plan("ix_messages_answers", PgMailStore.AnswerFirstSql, ("t", Guid.NewGuid()), ("mb", Guid.NewGuid()), ("mid", "x@y"))).Should()
            .Contain("Index Cond: (mail.f_answered_hashes(").And.NotContain("Seq Scan");
        (await Plan("ix_messages_kept", PgMailStore.ReleasedSql, ("failed", Array.Empty<Guid>()), ("lim", 10))).Should()
            .Contain("using plan_index", AtLeast.Twice()).And.NotContain("Seq Scan");
    }

    [Fact]
    public async Task Copying_a_very_large_folder_in_two_parts_takes_seconds()
    {
        // The second copy compared every message with every message already in the folder (the database did not know yet how many there
        // are), minutes for a folder of 80 000, with the mailbox locked: no mail came in meanwhile.
        var (tenant, tuan) = await MailboxOf("tuan@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var m = (await Deliver(tenant, Raw($"From: a@doitac.test\nTo: tuan@bluemail.test\nSubject: big {tag}\nMessage-ID: <{tag}@t>\n\nx\n"), new MailboxDelivery(tuan, [SystemLabels.Inbox])))[0].MessageId;
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var access = PgMailStore.SystemAccess(tenant, tuan);
        var folder = await store.CreateLabelAsync(access, "big " + tag, null, null, null);
        try
        {
            await stack.SqlAsync($"""
                INSERT INTO mail.messages (tenant_id, id, mailbox_id, blob_sha256, thread_id, rfc_message_id, received_at, size, modseq)
                    SELECT tenant_id, gen_random_uuid(), mailbox_id, blob_sha256, thread_id, 'big-{tag}-' || g, now(), 10, 1
                    FROM mail.messages, generate_series(1, 40000) g WHERE tenant_id = '{tenant}' AND id = '{m}';
                ANALYZE mail.messages; ANALYZE mail.message_labels;
                """);
            var ids = await db.Messages.IgnoreQueryFilters().Where(x => x.MailboxId == tuan && x.RfcMessageId!.StartsWith("big-" + tag)).Select(x => x.Id).ToListAsync();
            await store.ApplyAsync(access, ids[..20000], new MessageChange { AddLabels = [folder] });
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // 5 000 of them are in the folder already.
            (await store.ApplyAsync(access, ids[15000..], new MessageChange { AddLabels = [folder] })).Messages.Should().Be(20000);
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
            (await db.MessageLabels.IgnoreQueryFilters().Where(l => l.LabelId == folder).OrderBy(l => l.ImapUid).Select(l => l.MessageId).ToListAsync())
                .Should().Equal(ids, "new UIDs in the order given");
        }
        finally
        {
            await stack.SqlAsync($"""
                DELETE FROM mail.message_labels WHERE tenant_id = '{tenant}' AND message_id IN (SELECT id FROM mail.messages WHERE tenant_id = '{tenant}' AND rfc_message_id LIKE 'big-{tag}-%');
                DELETE FROM mail.messages WHERE tenant_id = '{tenant}' AND rfc_message_id LIKE 'big-{tag}-%';
                """);
        }
    }

    [Fact]
    public async Task An_old_message_imported_later_joins_by_subject_only_the_conversation_of_its_time()
    {
        // The window of 14 days had one side only: an old "Re: Invoice" that an import brings joined this week's conversation of that subject.
        var (tenant, minh) = await MailboxOf("minh@bluemail.test");
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var inbox = new MailboxDelivery(minh, [SystemLabels.Inbox]);
        MemoryStream Mail(string subject) => Raw($"From: a@doitac.test\nTo: minh@bluemail.test\nSubject: {subject} {id}\nMessage-ID: <{Guid.NewGuid():N}@doitac.test>\n\nx\n");
        var today = (await DeliverAt(now, tenant, Mail("Invoice"), inbox))[0].ThreadId;
        var old = (await DeliverAt(now.AddYears(-3), tenant, Mail("Re: Invoice"), inbox))[0].ThreadId;
        old.Should().NotBe(today);
        (await DeliverAt(now.AddYears(-3).AddDays(5), tenant, Mail("Re: Invoice"), inbox))[0].ThreadId.Should().Be(old);
        (await DeliverAt(now.AddDays(-3), tenant, Mail("Re: Invoice"), inbox))[0].ThreadId.Should().Be(today, "imported mail of the same days still joins");
    }

    [Fact]
    public async Task A_full_thread_takes_no_more_messages_and_the_next_starts_a_new_one()
    {
        // BUG-279: anyone could keep adding to a thread of someone's mailbox (a reference), and every reader loads all of it.
        var (tenant, minh) = await MailboxOf("minh@bluemail.test");
        var id = Guid.NewGuid().ToString("N");
        var first = await Deliver(tenant, Raw($"From: a@doitac.test\nTo: minh@bluemail.test\nSubject: Spam {id}\nMessage-ID: <{id}@doitac.test>\n\nx\n"),
            new MailboxDelivery(minh, [SystemLabels.Inbox]));
        var thread = first[0].ThreadId;
        Guid? last = null;
        for (var i = 1; i <= PgMailStore.MaxThreadMessages; i++)
        {
            var d = await Deliver(tenant, Raw($"From: a@doitac.test\nTo: minh@bluemail.test\nSubject: Re: Spam {id}\nMessage-ID: <{i}.{id}@doitac.test>\n"
                                              + $"In-Reply-To: <{id}@doitac.test>\nReferences: <{id}@doitac.test>\n\nx\n"), new MailboxDelivery(minh, [SystemLabels.Inbox]));
            if (i < PgMailStore.MaxThreadMessages)
            {
                d[0].ThreadId.Should().Be(thread);
            }
            else
            {
                last = d[0].ThreadId;
            }
        }

        last.Should().NotBe(thread, "the thread already holds its maximum");
        (await Scalar<long>("select count(*) from mail.messages where thread_id = @t and deleted_at is null", ("t", thread))).Should().Be(PgMailStore.MaxThreadMessages);
    }

    [Fact]
    public async Task Parallel_deliveries_get_unique_increasing_uids_and_modseqs()
    {
        var (tenant, mailbox) = await MailboxOf("ngoc@bluemail.test");
        var tasks = Enumerable.Range(0, 24).Select(i => Task.Run(() =>
            Deliver(tenant, Raw($"From: p@doitac.test\nTo: ngoc@bluemail.test\nSubject: parallel {i}\nMessage-ID: <p{i}-{Guid.NewGuid()}@t>\n\nbody {i}\n"),
                new MailboxDelivery(mailbox, [SystemLabels.Inbox])))).ToList();
        var results = (await Task.WhenAll(tasks)).SelectMany(x => x).ToList();
        results.Select(r => r.Modseq).Should().OnlyHaveUniqueItems();

        await using var c = new NpgsqlConnection(stack.ConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            select ml.imap_uid from mail.message_labels ml join mail.labels l on l.id = ml.label_id
            where l.mailbox_id = @mb and l.system_key = 'INBOX' order by ml.imap_uid
            """, c);
        cmd.Parameters.AddWithValue("mb", mailbox);
        var uids = new List<long>();
        await using (var rd = await cmd.ExecuteReaderAsync())
        {
            while (await rd.ReadAsync())
            {
                uids.Add(rd.GetInt64(0));
            }
        }

        uids.Should().OnlyHaveUniqueItems().And.HaveCountGreaterThanOrEqualTo(24);
        (await Scalar<long>("select uid_next from mail.labels where mailbox_id = @mb and system_key = 'INBOX'", ("mb", mailbox))).Should().BeGreaterThan(uids.Max());
    }

    [Fact]
    public async Task Search_vector_matches_without_accents_and_cjk_substrings()
    {
        var (tenant, mailbox) = await MailboxOf("mei@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var d = await Deliver(tenant, Raw($"From: a@doitac.test\nTo: mei@bluemail.test\nSubject: Hợp đồng {tag}\nMessage-ID: <{tag}@t>\nContent-Type: text/plain; charset=utf-8\n\n合同已经签署 请查收\n"),
            new MailboxDelivery(mailbox, [SystemLabels.Inbox]));
        var id = d[0].MessageId;

        async Task<bool> Matches(string q) => await Scalar<bool>(
            "select search_vector @@ plainto_tsquery('simple', public.f_unaccent(@q)) from mail.messages where id = @id", ("q", SearchText.Prepare(q)), ("id", id));

        (await Matches("hop dong")).Should().BeTrue("Vietnamese without diacritics");
        (await Matches("HỢP ĐỒNG")).Should().BeTrue("case-insensitive with diacritics");
        (await Matches("签署")).Should().BeTrue("CJK word inside a run without spaces");
        (await Matches("合同")).Should().BeTrue();
        (await Matches("không có")).Should().BeFalse();
    }

    [Fact]
    public async Task Delivery_publishes_a_change_event_and_refuses_a_mailbox_of_another_tenant()
    {
        var (tenant, mailbox) = await MailboxOf("yen@bluemail.test");
        var (_, foreign) = await MailboxOf("jonas@acme.test");
        await using var scope = stack.ApiScope();
        var valkey = scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>();
        var got = new TaskCompletionSource<string>();
        await valkey.GetSubscriber().SubscribeAsync(RedisChannel.Literal(ValkeyMailEvents.ChannelPrefix + mailbox.ToString("N")), (_, v) => got.TrySetResult(v!));

        await Deliver(tenant, Raw($"From: a@doitac.test\nTo: yen@bluemail.test\nSubject: ev\nMessage-ID: <{Guid.NewGuid()}@t>\n\nx\n"), new MailboxDelivery(mailbox, [SystemLabels.Inbox]));
        (await got.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Contain("message.added");

        var act = () => Deliver(tenant, Raw("From: a@doitac.test\nSubject: x\n\nx\n"), new MailboxDelivery(foreign, [SystemLabels.Inbox]));
        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
