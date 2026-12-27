using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.Compliance;
using BlueMail.Application.Features.Migration;
using BlueMail.Domain.Compliance;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>Phase 10: import (IMAP, mbox), legal hold, retention, eDiscovery, exports (PROMPT 7.5, 7.7).</summary>
[Collection(StackCollection.Name)]
public class ComplianceMigrationTests(StackFixture stack)
{
    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> f)
    {
        await using var scope = stack.ApiScope();
        return await f(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    private async Task<(Guid Tenant, Guid User, Guid Mailbox)> Who(string email) => await Db(async db =>
    {
        var u = await db.Users.IgnoreQueryFilters().Where(x => x.PrimaryEmail == email).Select(x => new { x.Id, x.TenantId }).SingleAsync();
        var mb = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == u.Id).Select(m => m.Id).SingleAsync();
        return (u.TenantId, u.Id, mb);
    });

    private static async Task<JsonElement> WaitJob(HttpClient api, string listUrl, Guid id)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var job = (await Data(await api.GetAsync(listUrl))).EnumerateArray().Single(j => j.GetProperty("id").GetGuid() == id);
            var status = job.GetProperty("status").GetString();
            if (status is "DONE" or "FAILED" or "CANCELLED")
            {
                return job;
            }

            watch.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(3), $"job {id} is {status}");
            await Task.Delay(500);
        }
    }

    private static (int Code, string Out) Tools(params string[] args)
    {
        var psi = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "exec", "bluemail-dev-tools-1" }.Concat(args))
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }

    private static readonly object Imap = new { host = "127.0.0.1", port = StackFixture.DoitacImapPort, tls = "IMPLICIT", username = "nguon@doitac.test", password = "Doitac-Imap-Dev-1" };

    [Fact]
    public async Task Download_my_data_keeps_a_few_copies_at_most()
    {
        // BUG-353: each finished export is a copy of the whole mailbox, kept 7 days; asked again as soon as one was done, a person
        // filled the store with copies.
        var (tenant, _, _) = await Who("thao@bluemail.test");
        var email = "copies-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        var userId = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == email).Select(u => u.Id).SingleAsync());
        var done = Enumerable.Range(0, BlueMail.Application.Features.Compliance.RequestUserExportHandler.MaxKeptOwn).Select(_ => new DataExport
        {
            Id = Guid.NewGuid(), TenantId = tenant, Kind = ExportKind.UserData, RequestedBy = userId, SubjectUserId = userId, Format = "MBOX",
            Status = JobStatus.Done, CreatedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
        }).ToList();
        await Db(async db =>
        {
            db.DataExports.AddRange(done);
            return await db.SaveChangesAsync();
        });

        var over = await api.PostAsync("/api/v1/me/export", null);
        over.StatusCode.Should().Be(HttpStatusCode.Conflict, await over.Content.ReadAsStringAsync());
        (await over.Content.ReadAsStringAsync()).Should().Contain("too_many_exports");

        // One of them expires: there is room again.
        await Db(db => db.DataExports.IgnoreQueryFilters().Where(x => x.Id == done[0].Id).ExecuteUpdateAsync(x => x.SetProperty(e => e.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
        (await api.PostAsync("/api/v1/me/export", null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Download_my_data_runs_once_at_a_time_even_when_asked_in_parallel()
    {
        // BUG-350: the "one export at a time" check read and then inserted; requests at once each queued a copy of the whole mailbox.
        var (tenant, _, _) = await Who("thao@bluemail.test");
        var email = "export-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => api.PostAsync("/api/v1/me/export", null))));
        answers.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1, string.Join(",", answers.Select(r => (int)r.StatusCode)));
        answers.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(7);
        var userId = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == email).Select(u => u.Id).SingleAsync());
        (await Db(db => db.DataExports.IgnoreQueryFilters().CountAsync(x => x.RequestedBy == userId))).Should().Be(1);
    }

    [Fact]
    public async Task Trying_a_mail_server_sign_in_is_limited_per_person_so_BlueMail_is_no_password_guesser()
    {
        // BUG-347: every try signs in to a server of the caller's choice; without a bound one person could guess passwords there
        // at the API's rate (600 a minute) from BlueMail's address.
        var (tenant, _, _) = await Who("thao@bluemail.test");
        async Task<HttpClient> Fresh()
        {
            var email = "imaptry-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
            var sub = await stack.SignInNewPersonAsync(tenant, email);
            return stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        }

        var source = new { host = "127.0.0.1", port = 25, tls = "IMPLICIT", username = "someone@doitac.test", password = "guess" };
        using var api = await Fresh();
        for (var i = 0; i < 20; i++)
        {
            var r = await api.PostAsJsonAsync("/api/v1/me/imports/test", source);
            r.StatusCode.Should().Be(HttpStatusCode.OK, $"try {i + 1} of the hour");
        }

        var over = await api.PostAsJsonAsync("/api/v1/me/imports/test", source);
        over.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, await over.Content.ReadAsStringAsync());
        (await api.PostAsJsonAsync("/api/v1/me/imports", source)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "starting an import tries too");
        using var other = await Fresh();
        (await other.PostAsJsonAsync("/api/v1/me/imports/test", source)).StatusCode.Should().Be(HttpStatusCode.OK, "the bound is per person");
    }

    [Fact]
    public async Task Imap_import_keeps_folders_flags_dates_and_never_imports_twice()
    {
        Tools("python", "/work/tests/interop/imap_source.py", "populate").Code.Should().Be(0, "the dev compose (doitac + tools) must be running");
        using var api = await Client("thao@bluemail.test");
        var (tenant, _, mailbox) = await Who("thao@bluemail.test");

        var test = await Data(await api.PostAsJsonAsync("/api/v1/me/imports/test", Imap));
        test.GetProperty("ok").GetBoolean().Should().BeTrue(test.ToString());
        test.GetProperty("messages").GetInt64().Should().Be(9);
        var wrong = await Data(await api.PostAsJsonAsync("/api/v1/me/imports/test", new { host = "127.0.0.1", port = StackFixture.DoitacImapPort, tls = "IMPLICIT", username = "nguon@doitac.test", password = "x" }));
        wrong.GetProperty("error").GetString().Should().Be("import_auth_failed");
        (await api.PostAsJsonAsync("/api/v1/me/imports", new { host = "127.0.0.1", port = 25, tls = "IMPLICIT", username = "a", password = "b" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "only IMAP ports (anti-SSRF)");

        var id = (await Data(await api.PostAsJsonAsync("/api/v1/me/imports", Imap))).GetGuid();
        (await api.PostAsJsonAsync("/api/v1/me/imports", Imap)).StatusCode.Should().Be(HttpStatusCode.Conflict, "one import per mailbox at a time");
        var job = await WaitJob(api, "/api/v1/me/imports", id);
        job.GetProperty("status").GetString().Should().Be("DONE", job.ToString());
        (job.GetProperty("imported").GetInt32(), job.GetProperty("skipped").GetInt32()).Should().Be((8, 1), "the \\Deleted message is not carried over");
        (await Db(db => db.ImportJobs.IgnoreQueryFilters().Where(j => j.Id == id).Select(j => j.PasswordCipher).SingleAsync())).Should().BeNull("the password is dropped");

        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var msgs = await db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == mailbox && m.ExpungedAt == null && m.RfcMessageId!.EndsWith("@khachhang.test"))
                .Select(m => new
                {
                    m.Subject, m.Seen, m.Flagged, m.Answered, m.ReceivedAt, m.Size,
                    Labels = db.MessageLabels.IgnoreQueryFilters().Where(ml => ml.MessageId == m.Id)
                        .Join(db.Labels.IgnoreQueryFilters(), ml => ml.LabelId, l => l.Id, (ml, l) => l.SystemKey ?? l.Name).ToList(),
                }).ToListAsync();
            msgs.Should().HaveCount(8);
            var contract = msgs.Single(m => m.Subject == "Hợp đồng số 12");
            (contract.Seen, contract.Flagged).Should().Be((true, true));
            contract.Labels.Should().Contain([SystemLabels.Inbox, SystemLabels.Starred]);
            msgs.Single(m => m.Subject == "Chưa đọc").Seen.Should().BeFalse();
            var sent = msgs.Single(m => m.Subject == "Re: Báo giá");
            (sent.Answered, sent.Labels.Contains(SystemLabels.Sent), sent.Labels.Contains(SystemLabels.Inbox)).Should().Be((true, true, false));
            msgs.Single(m => m.Subject == "Báo cáo Q4").Labels.Should().Contain("Q4");
            msgs.Single(m => m.Subject == "Hóa đơn GTGT").Labels.Should().Contain("Hóa đơn & chứng từ");
            msgs.Single(m => m.Subject == "Báo giá tháng 11").ReceivedAt.Year.Should().Be(2025, "INTERNALDATE is kept");
            msgs.Single(m => m.Subject == "Tệp lớn").Size.Should().BeGreaterThan(4_000_000);
            var q4 = await db.Labels.IgnoreQueryFilters().SingleAsync(l => l.MailboxId == mailbox && l.Name == "Q4");
            (await db.Labels.IgnoreQueryFilters().SingleAsync(l => l.Id == q4.ParentId)).Name.Should().Be("Dự án", "nested folders become nested labels");
        }

        // Imported mail runs no filters or auto-replies: no outgoing mail was produced.
        (await Db(db => db.OutboundMessages.IgnoreQueryFilters().CountAsync(o => o.TenantId == tenant && o.CreatedAt > DateTimeOffset.UtcNow.AddMinutes(-5)
                                                                              && o.EnvelopeFrom.StartsWith("thao")))).Should().Be(0);

        // Running it again imports nothing twice.
        var again = (await Data(await api.PostAsJsonAsync("/api/v1/me/imports", Imap))).GetGuid();
        var second = await WaitJob(api, "/api/v1/me/imports", again);
        (second.GetProperty("imported").GetInt32(), second.GetProperty("skipped").GetInt32()).Should().Be((0, 9));
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == mailbox && m.ExpungedAt == null && m.RfcMessageId!.EndsWith("@khachhang.test"))))
            .Should().Be(8);
    }

    /// <summary>Microsoft's identity platform as an import sees it: client credentials in, an access token out.</summary>
    private sealed class FakeM365Identity(string token) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            Requests.Add($"{request.RequestUri!.AbsolutePath} {form["grant_type"]} {form["client_id"]} {form["scope"]}");
            return form["client_secret"] == "app-secret"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { token_type = "Bearer", expires_in = 3599, access_token = token }) }
                : new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = JsonContent.Create(new { error = "invalid_client" }) };
        }
    }

    [Fact]
    public async Task A_microsoft_365_mailbox_is_imported_with_the_organisations_application_and_no_password()
    {
        // docs/14 section 9: Exchange Online takes only OAuth for IMAP. The source here is BlueMail's own IMAP server (it speaks
        // XOAUTH2 with BlueID tokens) behind the dev certificate the imports pin; the token comes from a fake identity platform.
        var (sourceTenant, _, _) = await Who("hoa@bluemail.test");
        var sourceEmail = "m365-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var sourceUser = await stack.SignInNewPersonAsync(sourceTenant, sourceEmail);
        var (_, _, sourceMailbox) = await Who(sourceEmail);
        var token = stack.BlueId.UserToken(sourceUser.ToString(), sourceTenant.ToString(), sourceEmail, licenses: ["mail.standard"]);
        var subject = "m365 " + Guid.NewGuid().ToString("N")[..10];
        // Two more whose content the source cannot read: they are reported, the rest still comes over.
        foreach (var (s, broken) in new[] { (subject + " a", true), (subject, false), (subject + " b", true) })
        {
            await using var scope = stack.ApiScope();
            var raw = new MemoryStream(Encoding.UTF8.GetBytes(
                $"From: x@doitac.test\r\nTo: {sourceEmail}\r\nSubject: {s}\r\nMessage-ID: <{Guid.NewGuid()}@m365.test>\r\n\r\nbody\r\n"));
            var sha = SHA256.HashData(raw.ToArray());
            var facts = MessageFacts.Extract(MimeMessage.Parse(raw), raw);
            raw.Position = 0;
            await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(
                sourceTenant, raw, facts, [new MailboxDelivery(sourceMailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow));
            if (broken)
            {
                await stack.Api.Services.GetRequiredService<Amazon.S3.IAmazonS3>().DeleteObjectAsync(BlobStore.Bucket, BlobStore.ObjectKey(sourceTenant, sha));
            }
        }

        // Enough for two fetch batches: the source connection is cut in the middle (as when a Microsoft 365 token expires).
        for (var i = 0; i < 30; i++)
        {
            await using var scope = stack.ApiScope();
            var raw = new MemoryStream(Encoding.UTF8.GetBytes(
                $"From: x@doitac.test\r\nTo: {sourceEmail}\r\nSubject: {subject} bulk {i}\r\nMessage-ID: <{Guid.NewGuid()}@m365.test>\r\n\r\nbody {i}\r\n"));
            var facts = MessageFacts.Extract(MimeMessage.Parse(raw), raw);
            raw.Position = 0;
            await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(
                sourceTenant, raw, facts, [new MailboxDelivery(sourceMailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow));
        }

        var tls = Path.Combine(StackFixture.RepoRoot(), "deploy", "dev", "postfix", "tls");
        using var pem = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(Path.Combine(tls, "cert.pem"), Path.Combine(tls, "key.pem"));
        var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(pem.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12), null);
        var logins = ActivatorUtilities.CreateInstance<BlueMail.Application.Features.MailAccess.MailLoginService>(stack.Api.Services);
        var registry = new BlueMail.Imap.ImapSessionRegistry(logins, stack.Api.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>());
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, StackFixture.ImapSourcePort);
        listener.Start();
        using var stop = new CancellationTokenSource();
        System.Net.Sockets.TcpClient? latest = null;
        var server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var tcp = await listener.AcceptTcpClientAsync(stop.Token);
                latest = tcp;
                _ = Task.Run(async () =>
                {
                    using (tcp)
                    {
                        var session = new BlueMail.Imap.ImapSession(tcp.GetStream(), implicitTls: true, IPAddress.Loopback, stack.Api.Services,
                            new BlueMail.Imap.ImapServerOptions { Hostname = "imap.test" }, () => cert, logins, registry,
                            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
                        await session.RunAsync(stop.Token);
                    }
                });
            }
        });

        var tokens = stack.Api.Services.GetRequiredService<BlueMail.Application.Features.Migration.M365AppTokens>();
        var identity = new FakeM365Identity(token);
        tokens.BackchannelHandler = identity;
        try
        {
            using var admin = await Client("lan@bluemail.test");
            var (_, target, targetMailbox) = await Who("anna@bluemail.test");
            const string clientId = "6f1d2c3b-0000-4000-8000-00000000a365";
            object Source(string secret) => new
            {
                host = "127.0.0.1", port = StackFixture.ImapSourcePort, tls = "IMPLICIT", username = sourceEmail, password = "",
                m365 = new { tenantId = "contoso.onmicrosoft.com", clientId, clientSecret = secret },
            };

            var wrong = await Data(await admin.PostAsJsonAsync("/api/v1/me/imports/test", Source("not-the-secret")));
            wrong.GetProperty("error").GetString().Should().Be("import_app_refused");
            (await admin.PostAsJsonAsync("/api/v1/admin/imports", new { userId = target, source = new { host = "127.0.0.1", port = StackFixture.ImapSourcePort, tls = "IMPLICIT",
                username = sourceEmail, password = "", m365 = new { tenantId = "../evil", clientId, clientSecret = "x" } } }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest, "the tenant becomes a path segment at Microsoft: only a GUID or a domain name");

            var test = await Data(await admin.PostAsJsonAsync("/api/v1/me/imports/test", Source("app-secret")));
            test.GetProperty("ok").GetBoolean().Should().BeTrue(test.ToString());

            var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/imports", new { userId = target, source = Source("app-secret") }))).GetGuid();
            var sourcePrefix = $"imap:127.0.0.1:{sourceEmail}:";
            var cut = Task.Run(async () =>
            {
                while (await Db(db => db.ImportedMessages.IgnoreQueryFilters().CountAsync(x => x.MailboxId == targetMailbox && x.SourceKey.StartsWith(sourcePrefix))) < 10)
                {
                    await Task.Delay(10);
                }

                latest!.Client.Close();
            });
            var job = await WaitJob(admin, "/api/v1/admin/imports", id);
            cut.IsCompletedSuccessfully.Should().BeTrue("the source connection was cut during the import");
            job.GetProperty("status").GetString().Should().Be("DONE", job.ToString());
            (job.GetProperty("imported").GetInt32(), job.GetProperty("skipped").GetInt32(), job.GetProperty("failed").GetInt32())
                .Should().Be((31, 0, 2), "the second connection neither repeats nor recounts what the first one took");
            (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == targetMailbox && m.Subject!.StartsWith(subject) && m.ExpungedAt == null)))
                .Should().Be(31);
            identity.Requests.Count.Should().Be(4, "the wrong secret, the test, and one token for each of the job's two connections");
            (await Db(db => db.ImportErrors.IgnoreQueryFilters().Where(e => e.JobId == id).Select(e => e.Code).ToListAsync()))
                .Should().Equal(["source_unreadable", "source_unreadable"], "the two messages the source could not give are reported");
            (await admin.GetAsync($"/api/v1/me/imports/{id}/errors.csv")).IsSuccessStatusCode.Should().BeTrue();
            // Who started an import for someone else sees it only while a migration administrator (BUG-210).
            var lan = await Db(db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
            using (var demoted = stack.BlueIdClient(stack.BlueId.UserToken(lan.BlueIdSub!, lan.TenantId.ToString(), lan.PrimaryEmail, licenses: ["mail.standard"])))
            {
                (await demoted.GetAsync($"/api/v1/me/imports/{id}/errors.csv")).StatusCode.Should().Be(HttpStatusCode.NotFound);
                (await demoted.PostAsync($"/api/v1/me/imports/{id}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            }
            (await Db(db => db.Messages.IgnoreQueryFilters().AnyAsync(m => m.MailboxId == targetMailbox && m.Subject == subject && m.ExpungedAt == null)))
                .Should().BeTrue("the Microsoft 365 mail arrived in anna's mailbox");
            (await Db(db => db.ImportJobs.IgnoreQueryFilters().Where(j => j.Id == id).Select(j => new { j.PasswordCipher, j.OAuthClientId }).SingleAsync()))
                .Should().BeEquivalentTo(new { PasswordCipher = (byte[]?)null, OAuthClientId = clientId }, "the secret is dropped when the job ends");
            identity.Requests.Should().Contain($"/contoso.onmicrosoft.com/oauth2/v2.0/token client_credentials {clientId} https://outlook.office365.com/.default");
        }
        finally
        {
            tokens.BackchannelHandler = null;
            await stop.CancelAsync();
            listener.Stop();
            await stack.Api.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase().KeyDeleteAsync("bm:authfail:u:" + sourceEmail);
            await Task.WhenAny(server, Task.Delay(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task A_damaged_entry_of_a_zip_leaves_the_other_messages_of_the_import()
    {
        // BUG-565: one entry that could not be unpacked (damaged, or behind a password) ended the import, at every try at the same place.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[] { "first", "damaged", "locked", "last" })
            {
                await using var w = zip.CreateEntry(name + ".eml").Open();
                await w.WriteAsync(Encoding.ASCII.GetBytes($"From: a@doitac.test\r\nSubject: {tag} {name}\r\nMessage-ID: <{name}.{tag}@doitac.test>\r\n\r\n{new string('x', 200)}\r\n"));
            }
        }

        var bytes = file.ToArray();
        int At(string name, bool last) => last ? bytes.AsSpan().LastIndexOf(Encoding.ASCII.GetBytes(name)) : bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(name));
        var data = At("damaged.eml", false) + "damaged.eml".Length + BitConverter.ToUInt16(bytes, At("damaged.eml", false) - 30 + 28);
        bytes.AsSpan(data, 8).Fill(0xFF); // not a deflate block
        bytes[At("locked.eml", false) - 30 + 8] = 99; // AES encryption, in the entry's header and in the directory
        bytes[At("locked.eml", true) - 46 + 10] = 99;

        var upload = await UploadAsync("kenji@bluemail.test", "old mail.zip", bytes);
        using var api = await Client("kenji@bluemail.test");
        var id = (await Data(await api.PostAsJsonAsync("/api/v1/me/imports/file", new { uploadId = upload }))).GetGuid();
        var job = await WaitJob(api, "/api/v1/me/imports", id);
        job.GetProperty("status").GetString().Should().Be("DONE", job.ToString());
        (job.GetProperty("imported").GetInt32(), job.GetProperty("failed").GetInt32()).Should().Be((2, 2));
        (await Db(db => db.ImportErrors.IgnoreQueryFilters().Where(e => e.JobId == id).OrderBy(e => e.Folder).Select(e => e.Folder + " " + e.Code).ToListAsync()))
            .Should().Equal("damaged.eml unreadable", "locked.eml unreadable");
    }

    [Fact]
    public async Task A_zip_of_mbox_files_is_imported_and_a_file_without_mail_says_so()
    {
        // BUG-694: only .eml files of a zip were read; a Takeout, or BlueMail's own export, ended "done" with nothing imported.
        var tag = Guid.NewGuid().ToString("N")[..8];
        async Task<byte[]> Zip(string entry)
        {
            var file = new MemoryStream();
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                await using var w = zip.CreateEntry(entry).Open();
                foreach (var n in new[] { 1, 2 })
                {
                    await Mbox.WriteMessageAsync(w, "a@x.test", DateTimeOffset.UtcNow, new MemoryStream(
                        Encoding.UTF8.GetBytes($"From: a@x.test\r\nSubject: zip{n} {tag}\r\nMessage-ID: <z{n}{tag}@x>\r\n\r\nHello\r\n")), default);
                }
            }

            return file.ToArray();
        }

        using var api = await Client("kenji@bluemail.test");
        async Task<JsonElement> Import(byte[] bytes)
        {
            var upload = await UploadAsync("kenji@bluemail.test", $"export-{tag}.zip", bytes);
            return await WaitJob(api, "/api/v1/me/imports", (await Data(await api.PostAsJsonAsync("/api/v1/me/imports/file", new { uploadId = upload }))).GetGuid());
        }

        var job = await Import(await Zip("Takeout/Mail/Bills.mbox"));
        (job.GetProperty("status").GetString(), job.GetProperty("imported").GetInt32()).Should().Be(("DONE", 2), job.ToString());
        var (_, _, mailbox) = await Who("kenji@bluemail.test");
        var parent = await Db(db => db.Labels.IgnoreQueryFilters().SingleAsync(l => l.MailboxId == mailbox && l.Name == $"export-{tag}"));
        var label = await Db(db => db.Labels.IgnoreQueryFilters().SingleAsync(l => l.ParentId == parent.Id));
        label.Name.Should().Be("Bills");
        (await Db(db => db.MessageLabels.IgnoreQueryFilters().CountAsync(l => l.LabelId == label.Id))).Should().Be(2);

        var empty = await Import(await Zip("readme.txt"));
        (empty.GetProperty("status").GetString(), empty.GetProperty("error").GetString()).Should().Be(("FAILED", "import_file_empty"), empty.ToString());
    }

    [Fact]
    public async Task A_source_folder_that_does_not_open_or_has_no_name_and_a_label_deleted_meanwhile_stop_no_import()
    {
        // BUG-566: a folder the server would not open failed the whole import (and the connection test said "wrong password"); mail of a
        // folder named with a space, or below a label the person deleted while the import ran, was not imported.
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string email = "kenji@bluemail.test";
        var (_, _, mailbox) = await Who(email);
        using var api = await Client(email);
        async Task DeleteParentLabel()
        {
            var parent = await Db(db => db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == mailbox && l.Name == "Old " + tag && l.DeletedAt == null).Select(l => (Guid?)l.Id).SingleOrDefaultAsync());
            if (parent is { } p)
            {
                (await api.DeleteAsync($"/api/v1/mail/labels/{p}")).EnsureSuccessStatusCode();
            }
        }

        var tls = Path.Combine(StackFixture.RepoRoot(), "deploy", "dev", "postfix", "tls");
        using var pem = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(Path.Combine(tls, "cert.pem"), Path.Combine(tls, "key.pem"));
        using var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(pem.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12), null);
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, StackFixture.ImapSourcePort);
        listener.Start();
        using var stop = new CancellationTokenSource();
        string[] folders = [$"Old {tag}/One", "Locked", $"Old {tag}/Two", " "];
        async Task ServeAsync(System.Net.Sockets.TcpClient tcp)
        {
            using var _ = tcp;
            await using var ssl = new System.Net.Security.SslStream(tcp.GetStream());
            await ssl.AuthenticateAsServerAsync(cert);
            using var reader = new StreamReader(ssl, Encoding.Latin1);
            Task Say(string text) => ssl.WriteAsync(Encoding.Latin1.GetBytes(text)).AsTask();
            await Say("* OK [CAPABILITY IMAP4rev1] ready\r\n");
            var open = "";
            while (await reader.ReadLineAsync(stop.Token) is { } line)
            {
                var id = line[..line.IndexOf(' ', StringComparison.Ordinal)];
                var cmd = line[(id.Length + 1)..];
                if (cmd.StartsWith("LIST", StringComparison.Ordinal))
                {
                    await Say(string.Concat(folders.Select(f => $"* LIST () \"/\" \"{f}\"\r\n")));
                }
                else if (cmd.StartsWith("EXAMINE", StringComparison.Ordinal))
                {
                    open = folders.Single(f => cmd.EndsWith($"\"{f}\"", StringComparison.Ordinal) || cmd == "EXAMINE " + f);
                    if (open == "Locked")
                    {
                        await Say(id + " NO [NOPERM] you may not open it\r\n");
                        continue;
                    }

                    await Say("* 1 EXISTS\r\n* OK [UIDVALIDITY 7] ok\r\n");
                }
                else if (cmd.StartsWith("UID SEARCH", StringComparison.Ordinal))
                {
                    await Say("* SEARCH 1\r\n");
                }
                else if (cmd.StartsWith("UID FETCH", StringComparison.Ordinal))
                {
                    var n = Array.IndexOf(folders, open);
                    var body = $"From: a@doitac.test\r\nSubject: {tag} {n}\r\nMessage-ID: <f{n}.{tag}@doitac.test>\r\n\r\nx\r\n";
                    var withBody = cmd.Contains("BODY", StringComparison.Ordinal);
                    if (withBody && open.EndsWith("/Two", StringComparison.Ordinal))
                    {
                        await DeleteParentLabel();
                    }

                    await Say($"* 1 FETCH (UID 1 FLAGS (\\Seen) INTERNALDATE \"14-Dec-2026 09:00:00 +0700\" RFC822.SIZE {body.Length}" + (withBody ? $" BODY[] {{{body.Length}}}\r\n{body}" : "") + ")\r\n");
                }

                await Say(id + " OK done\r\n");
            }
        }

        var server = Task.Run(async () =>
        {
            while (true)
            {
                var tcp = await listener.AcceptTcpClientAsync(stop.Token);
                _ = Task.Run(() => ServeAsync(tcp));
            }
        });
        try
        {
            var source = new { host = "127.0.0.1", port = StackFixture.ImapSourcePort, tls = "IMPLICIT", username = $"old-{tag}@doitac.test", password = "secret" };
            var test = await Data(await api.PostAsJsonAsync("/api/v1/me/imports/test", source));
            var id = (await Data(await api.PostAsJsonAsync("/api/v1/me/imports", source))).GetGuid();
            var job = await WaitJob(api, "/api/v1/me/imports", id);
            var errors = await Db(db => db.ImportErrors.IgnoreQueryFilters().Where(e => e.JobId == id).Select(e => e.Folder + " " + e.Code).ToListAsync());
            using (new FluentAssertions.Execution.AssertionScope())
            {
                (test.GetProperty("ok").GetBoolean(), test.GetProperty("messages").GetInt64()).Should().Be((true, 3L), test.ToString());
                job.GetProperty("status").GetString().Should().Be("DONE", job.ToString());
                (job.GetProperty("imported").GetInt32(), job.GetProperty("failed").GetInt32()).Should().Be((3, 1));
                errors.Should().Equal("Locked source_folder_unreadable");
            }
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await Task.WhenAny(server, Task.Delay(TimeSpan.FromSeconds(5)));
            await DeleteParentLabel();
        }
    }

    [Theory] // BUG-1030: with All Mail hidden from IMAP only Spam and Trash came over, and the import said "done"
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gmail_is_imported_whole_whether_or_not_it_shows_all_mail(bool hidden)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string email = "kenji@bluemail.test";
        var (_, _, mailbox) = await Who(email);
        using var api = await Client(email);
        // Folder, special use, the messages in it by number; Gmail leaves the open folder out of a message's labels.
        (string Name, string Use, int[] Mail)[] folders =
        [
            ("INBOX", "", [1]), ("Work " + tag, "", [1]), ("[Gmail]/Sent Mail", "\\Sent", [2]), ("[Gmail]/Spam", "\\Junk", [3]), ("[Gmail]/Trash", "\\Trash", [4]),
            .. hidden ? Array.Empty<(string, string, int[])>() : [("[Gmail]/All Mail", "\\All", [1, 2, 5])],
        ];
        string Labels(string folder, int n) => n switch
        {
            1 => folder == "INBOX" ? $"\"Work {tag}\"" : folder.StartsWith("Work", StringComparison.Ordinal) ? "\\Inbox" : $"\\Inbox \"Work {tag}\"",
            2 => folder.EndsWith("Sent Mail", StringComparison.Ordinal) ? "" : "\\Sent",
            _ => "",
        };

        var tls = Path.Combine(StackFixture.RepoRoot(), "deploy", "dev", "postfix", "tls");
        using var pem = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPemFile(Path.Combine(tls, "cert.pem"), Path.Combine(tls, "key.pem"));
        using var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(pem.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12), null);
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, StackFixture.ImapSourcePort);
        listener.Start();
        using var stop = new CancellationTokenSource();
        async Task ServeAsync(System.Net.Sockets.TcpClient tcp)
        {
            using var _ = tcp;
            await using var ssl = new System.Net.Security.SslStream(tcp.GetStream());
            await ssl.AuthenticateAsServerAsync(cert);
            using var reader = new StreamReader(ssl, Encoding.Latin1);
            Task Say(string text) => ssl.WriteAsync(Encoding.Latin1.GetBytes(text)).AsTask();
            await Say("* OK [CAPABILITY IMAP4rev1 SPECIAL-USE X-GM-EXT-1] ready\r\n");
            var open = folders[0];
            while (await reader.ReadLineAsync(stop.Token) is { } line)
            {
                var id = line[..line.IndexOf(' ', StringComparison.Ordinal)];
                var cmd = line[(id.Length + 1)..];
                if (cmd.StartsWith("CAPABILITY", StringComparison.Ordinal))
                {
                    await Say("* CAPABILITY IMAP4rev1 SPECIAL-USE X-GM-EXT-1\r\n");
                }
                else if (cmd.StartsWith("LIST", StringComparison.Ordinal))
                {
                    await Say(string.Concat(folders.Select(f => $"* LIST ({f.Use}) \"/\" \"{f.Name}\"\r\n")));
                }
                else if (cmd.StartsWith("EXAMINE", StringComparison.Ordinal))
                {
                    open = folders.Single(f => cmd.EndsWith($"\"{f.Name}\"", StringComparison.Ordinal) || cmd == "EXAMINE " + f.Name);
                    await Say($"* {open.Mail.Length} EXISTS\r\n* OK [UIDVALIDITY 7] ok\r\n");
                }
                else if (cmd.StartsWith("UID SEARCH", StringComparison.Ordinal))
                {
                    await Say($"* SEARCH {string.Join(' ', open.Mail)}\r\n");
                }
                else if (cmd.StartsWith("UID FETCH", StringComparison.Ordinal))
                {
                    for (var i = 0; i < open.Mail.Length; i++)
                    {
                        var n = open.Mail[i];
                        var body = $"From: a@doitac.test\r\nSubject: {tag} {n}\r\nMessage-ID: <g{n}.{tag}@doitac.test>\r\n\r\nx\r\n";
                        await Say($"* {i + 1} FETCH (UID {n} FLAGS (\\Seen) INTERNALDATE \"14-Dec-2026 09:00:00 +0700\" RFC822.SIZE {body.Length} X-GM-LABELS ({Labels(open.Name, n)})"
                            + (cmd.Contains("BODY", StringComparison.Ordinal) ? $" BODY[] {{{body.Length}}}\r\n{body}" : "") + ")\r\n");
                    }
                }

                await Say(id + " OK done\r\n");
            }
        }

        var server = Task.Run(async () =>
        {
            while (true)
            {
                var tcp = await listener.AcceptTcpClientAsync(stop.Token);
                _ = Task.Run(() => ServeAsync(tcp));
            }
        });
        try
        {
            var source = new { host = "127.0.0.1", port = StackFixture.ImapSourcePort, tls = "IMPLICIT", username = $"gmail-{tag}@doitac.test", password = "secret" };
            var test = await Data(await api.PostAsJsonAsync("/api/v1/me/imports/test", source));
            var id = (await Data(await api.PostAsJsonAsync("/api/v1/me/imports", source))).GetGuid();
            var job = await WaitJob(api, "/api/v1/me/imports", id);
            var errors = await Db(db => db.ImportErrors.IgnoreQueryFilters().Where(e => e.JobId == id).Select(e => e.Code).ToListAsync());
            var mail = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                       where m.MailboxId == mailbox && m.Subject!.StartsWith(tag)
                                       select m.Subject + ": " + string.Join(",", (from ml in db.MessageLabels.IgnoreQueryFilters()
                                                                                    join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                                                                    where ml.MessageId == m.Id
                                                                                    orderby l.Name select l.Name))).ToListAsync());
            using (new FluentAssertions.Execution.AssertionScope())
            {
                job.GetProperty("status").GetString().Should().Be("DONE", job.ToString());
                test.GetProperty("messages").GetInt64().Should().Be(5, test.ToString());
                errors.Should().Equal(hidden ? ["gmail_all_mail_hidden"] : []);
                mail.Select(m => m[(tag.Length + 1)..][..1]).Order().Should().Equal(hidden ? ["1", "2", "3", "4"] : ["1", "2", "3", "4", "5"]);
                mail.Single(m => m.StartsWith(tag + " 1", StringComparison.Ordinal)).Should().Contain("Work " + tag);
            }
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await Task.WhenAny(server, Task.Delay(TimeSpan.FromSeconds(5)));
        }
    }

    private async Task<Guid> UploadAsync(string email, string fileName, byte[] content)
    {
        var (tenant, user, _) = await Who(email);
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<UploadStore>();
        var up = new Upload
        {
            Id = Guid.NewGuid(), TenantId = tenant, UserId = user, FileName = fileName, Length = content.Length, Offset = content.Length, Chunks = 1,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), ScanStatus = "Clean",
        };
        await store.PutChunkAsync(tenant, up.Id, 0, content, default);
        db.Uploads.Add(up);
        await db.SaveChangesAsync();
        return up.Id;
    }

    [Fact]
    public async Task Expired_uploads_leave_storage_unless_a_draft_or_an_unfinished_import_still_needs_them()
    {
        // docs/00 D40 "uploads expire": nothing removed them from S3 before.
        var (tenant, user, mailbox) = await Who("lan@bluemail.test");
        var stale = await UploadAsync("lan@bluemail.test", "cu.txt", "old"u8.ToArray());
        var inDraft = await UploadAsync("lan@bluemail.test", "nhap.txt", "draft"u8.ToArray());
        var importing = await UploadAsync("lan@bluemail.test", "nhap.mbox", "mbox"u8.ToArray());
        var fresh = await UploadAsync("lan@bluemail.test", "moi.txt", "new"u8.ToArray());
        // BUG-400: a draft of anyone in the tenant naming the upload kept it: someone else's draft kept Lan's file past its expiry.
        var othersDraft = await UploadAsync("lan@bluemail.test", "khac.txt", "other"u8.ToArray());
        var (_, other, otherMailbox) = await Who("tuan@bluemail.test");
        await Db(async db =>
        {
            db.Drafts.Add(new Draft
            {
                TenantId = tenant, MailboxId = otherMailbox, UserId = other,
                State = JsonSerializer.Serialize(new { subject = "x", attachments = new[] { new { kind = "upload", uploadId = othersDraft.ToString(), fileName = "khac.txt" } } }),
            });
            await db.Uploads.IgnoreQueryFilters().Where(u => u.Id == stale || u.Id == inDraft || u.Id == importing || u.Id == othersDraft)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddDays(-1)));
            db.Drafts.Add(new Draft
            {
                TenantId = tenant, MailboxId = mailbox, UserId = user,
                State = JsonSerializer.Serialize(new { subject = "x", attachments = new[] { new { kind = "upload", uploadId = inDraft.ToString(), fileName = "nhap.txt" } } }),
            });
            // Running with a lease held (the API's own import worker leaves it alone).
            db.ImportJobs.Add(new Domain.Migration.ImportJob { Id = Guid.NewGuid(), TenantId = tenant, UserId = user, RequestedBy = user, Source = Domain.Migration.ImportSource.Mbox,
                UploadId = importing, UploadChunks = 1, Status = JobStatus.Running, CreatedAt = DateTimeOffset.UtcNow, LockedUntil = DateTimeOffset.UtcNow.AddHours(1) });
            return await db.SaveChangesAsync();
        });

        await stack.Api.Services.GetRequiredService<Application.Jobs.PeriodicJobs>().CollectUploadsAsync(default);

        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<UploadStore>();
        async Task<bool> Stored(Guid id)
        {
            try
            {
                await store.ReadAllAsync(tenant, id, 1, default);
                return true;
            }
            catch (Amazon.S3.AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }
        }

        (await Stored(stale)).Should().BeFalse();
        (await Stored(othersDraft)).Should().BeFalse("only the owner's drafts keep an upload");
        (await Db(db => db.Uploads.IgnoreQueryFilters().Where(u => u.Id == stale).Select(u => u.DeletedAt).SingleAsync())).Should().NotBeNull();
        (await Stored(inDraft)).Should().BeTrue("a draft still names it");
        (await Stored(importing)).Should().BeTrue("the import has not read it yet");
        (await Stored(fresh)).Should().BeTrue();
        await Db(db => db.ImportJobs.IgnoreQueryFilters().Where(j => j.UploadId == importing).ExecuteUpdateAsync(j => j.SetProperty(x => x.Status, JobStatus.Cancelled)));
    }

    [Fact]
    public async Task One_organisations_import_does_not_keep_the_others_waiting()
    {
        // BUG-428: one loop ran every organisation's imports, oldest first, for as long as each took.
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var tag = "lane-" + Guid.NewGuid().ToString("N")[..8];
        var (tenant, user) = await Db(async db =>
        {
            var u = await db.Users.IgnoreQueryFilters().Where(x => x.PrimaryEmail == "tuan@bluemail.test").Select(x => new { x.TenantId, x.Id }).SingleAsync();
            return (u.TenantId, u.Id);
        });
        var other = await Db(async db =>
        {
            var u = await db.Users.IgnoreQueryFilters().Where(x => x.PrimaryEmail == "tomas@acme.test").Select(x => new { x.TenantId, x.Id }).SingleAsync();
            return (u.TenantId, u.Id);
        });
        Domain.Migration.ImportJob Job(Guid id, Guid t, Guid u, JobStatus status, int minutesAgo) => new()
        {
            Id = id, TenantId = t, UserId = u, RequestedBy = u, Source = Domain.Migration.ImportSource.Mbox, FileName = tag, Status = status,
            LockedUntil = status == JobStatus.Running ? DateTimeOffset.UtcNow.AddMinutes(4) : null, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
        };
        var colleague = await Db(db => db.Users.IgnoreQueryFilters().Where(x => x.PrimaryEmail == "mei@bluemail.test").Select(x => x.Id).SingleAsync());
        await Db(async db =>
        {
            var endless = Job(a, tenant, user, JobStatus.Queued, 99999);
            (endless.Source, endless.Host, endless.Port, endless.Username) = (Domain.Migration.ImportSource.Imap, "127.0.0.1", StackFixture.ImapSourcePort, tag);
            endless.PasswordCipher = await stack.Api.Services.GetRequiredService<BlueMail.Infrastructure.Security.TenantKeyProvider>().EncryptAsync(tenant, "import-password", a, "x"u8.ToArray(), default);
            db.ImportJobs.AddRange(Job(Guid.NewGuid(), tenant, colleague, JobStatus.Running, 100000), endless, Job(b, other.Item1, other.Item2, JobStatus.Queued, 99998));
            return await db.SaveChangesAsync();
        });
        async Task<(JobStatus Status, string? Error)> State(Guid id) => await Db(async db =>
        {
            var j = await db.ImportJobs.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == id);
            return (j.Status, j.Error);
        });
        var worker = stack.Api.Services.GetRequiredService<Application.Features.Migration.ImportWorker>();
        var usual = worker.MaxRun;
        var silent = new System.Net.Sockets.TcpListener(IPAddress.Loopback, StackFixture.ImapSourcePort); // takes the connection and never says a word
        silent.Start();
        try
        {
            // The API's own import loop may take a job before the calls here: what counts is which job ran, not who ran it.
            for (var i = 0; i < 100 && (await State(b)).Status != JobStatus.Failed; i++)
            {
                await worker.RunOnceAsync(default);
                await Task.Delay(100);
            }

            (await State(b)).Status.Should().Be(JobStatus.Failed, "the other organisation's job ran (it has no file)");
            (await State(a)).Status.Should().Be(JobStatus.Queued, "its organisation has one running");

            // A run has an end. The API's own loop may be the one that takes the job, so the time is set on its worker; and the job must
            // outlast that time by itself: one without a file failed on its own before a time of zero was even noticed.
            worker.MaxRun = TimeSpan.FromSeconds(1);
            await Db(db => db.ImportJobs.IgnoreQueryFilters().Where(j => j.FileName == tag && j.Status == JobStatus.Running).ExecuteDeleteAsync());
            for (var i = 0; i < 100 && (await State(a)).Status is JobStatus.Queued or JobStatus.Running; i++)
            {
                await worker.RunOnceAsync(default);
                await Task.Delay(100);
            }

            (await State(a)).Should().Be((JobStatus.Failed, "import_too_long"));
        }
        finally
        {
            worker.MaxRun = usual;
            silent.Stop();
            await Db(db => db.ImportJobs.IgnoreQueryFilters().Where(j => j.FileName == tag).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task Mbox_import_reads_takeout_labels_and_unquotes_from_lines()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var file = new MemoryStream();
        var body1 = $"X-Gmail-Labels: Inbox,Starred,\"Khách hàng, VIP\",Unread\r\nFrom: a@x.test\r\nSubject: mbox1 {tag}\r\nMessage-ID: <m1{tag}@x>\r\n\r\nHello\r\nFrom the start\r\n>From quoted\r\n";
        var body2 = $"Status: RO\r\nX-Status: A\r\nFrom: b@x.test\r\nSubject: mbox2 {tag}\r\nMessage-ID: <m2{tag}@x>\r\nDate: Mon, 6 Jan 2025 10:00:00 +0700\r\n\r\nPlain\r\n";
        await Mbox.WriteMessageAsync(file, "a@x.test", new DateTimeOffset(2024, 12, 1, 8, 0, 0, TimeSpan.Zero), new MemoryStream(Encoding.UTF8.GetBytes(body1)), default);
        await Mbox.WriteMessageAsync(file, null, new DateTimeOffset(2025, 1, 6, 3, 0, 0, TimeSpan.Zero), new MemoryStream(Encoding.UTF8.GetBytes(body2)), default);
        Encoding.UTF8.GetString(file.ToArray()).Should().Contain("\n>From the start\n").And.Contain("\n>>From quoted\n");

        using var api = await Client("ngoc@bluemail.test");
        var upload = await UploadAsync("ngoc@bluemail.test", $"takeout-{tag}.mbox", file.ToArray());
        var id = (await Data(await api.PostAsJsonAsync("/api/v1/me/imports/file", new { uploadId = upload }))).GetGuid();
        var job = await WaitJob(api, "/api/v1/me/imports", id);
        var errors = await Db(db => db.ImportErrors.IgnoreQueryFilters().Where(e => e.JobId == id).Select(e => e.Code + " " + e.Detail).ToListAsync());
        (job.GetProperty("status").GetString(), job.GetProperty("imported").GetInt32()).Should().Be(("DONE", 2), string.Join("; ", errors));

        var (tenant, _, mailbox) = await Who("ngoc@bluemail.test");
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var m1 = await db.Messages.IgnoreQueryFilters().SingleAsync(m => m.MailboxId == mailbox && m.Subject == "mbox1 " + tag);
        (m1.Seen, m1.Flagged).Should().Be((false, true));
        (await db.MessageLabels.IgnoreQueryFilters().Where(ml => ml.MessageId == m1.Id).Join(db.Labels.IgnoreQueryFilters(), ml => ml.LabelId, l => l.Id, (ml, l) => l.SystemKey ?? l.Name)
            .ToListAsync()).Should().Contain([SystemLabels.Inbox, "Khách hàng, VIP"]);
        using var raw = new MemoryStream();
        await store.CopyRawAsync(PgMailStore.SystemAccess(tenant, mailbox), m1.Id, raw);
        Encoding.UTF8.GetString(raw.ToArray()).Should().Contain("\r\nFrom the start\r\n>From quoted\r\n", "mboxrd quoting is undone exactly once");
        var m2 = await db.Messages.IgnoreQueryFilters().SingleAsync(m => m.MailboxId == mailbox && m.Subject == "mbox2 " + tag);
        (m2.Seen, m2.Answered).Should().Be((true, true));
        (await db.MessageLabels.IgnoreQueryFilters().Where(ml => ml.MessageId == m2.Id).Join(db.Labels.IgnoreQueryFilters(), ml => ml.LabelId, l => l.Id, (ml, l) => l.Name)
            .ToListAsync()).Should().Contain($"takeout-{tag}", "a file without labels goes under a label named after it");
    }

    [Theory]
    [InlineData("Inbox", "Trash", SystemLabels.Inbox)]
    [InlineData("Trash", "Inbox", SystemLabels.Inbox)]
    [InlineData("Spam", "Sent", SystemLabels.Sent)]
    public async Task The_deleted_copy_of_imported_mail_does_not_take_the_kept_one_with_it(string first, string second, string label)
    {
        // BUG-693: both copies are one message here, and with the label of the deleted one it was in Trash, deleted for good after 30 days.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (tenant, _, mailbox) = await Who("ngoc@bluemail.test");
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var importer = scope.ServiceProvider.GetRequiredService<MailImporter>();
        var access = PgMailStore.SystemAccess(tenant, mailbox);
        var labels = new ImportLabels(store, access);
        foreach (var (folder, n) in new[] { (first, 1), (second, 2) })
        {
            var mail = new MemoryStream(Encoding.UTF8.GetBytes($"From: a@x.test\r\nSubject: copy {tag}\r\nMessage-ID: <copy{tag}@x>\r\n\r\nHello\r\n"));
            await importer.ImportAsync(access, new ImportItem($"copy-{tag}-{n}", mail, null, [folder.ToUpperInvariant()], [], true), labels, default);
        }

        var message = await db.Messages.IgnoreQueryFilters().SingleAsync(m => m.MailboxId == mailbox && m.Subject == "copy " + tag);
        (await store.InSystemLabelsAsync(access, [message.Id], [SystemLabels.Trash, SystemLabels.Spam], default)).Should().BeEmpty();
        (await store.InSystemLabelsAsync(access, [message.Id], [label], default)).Should().ContainSingle();
    }

    [Fact]
    public async Task Different_messages_with_one_message_id_are_all_moved()
    {
        // BUG-695: a scanner that gives every mail the same Message-ID: only the first was moved, the others were counted as moved.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (tenant, _, mailbox) = await Who("ngoc@bluemail.test");
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var importer = scope.ServiceProvider.GetRequiredService<MailImporter>();
        var access = PgMailStore.SystemAccess(tenant, mailbox);
        var labels = new ImportLabels(store, access);
        var n = 0;
        async Task<ImportOutcome> Move(string subject, int day, string extra = "")
        {
            var mail = new MemoryStream(Encoding.UTF8.GetBytes(
                $"From: scan@x.test\r\nSubject: {subject} {tag}\r\nMessage-ID: <scan{tag}@x>\r\nDate: {day:00} Dec 2026 09:00:00 +0700\r\n{extra}\r\nHello\r\n"));
            return (await importer.ImportAsync(access, new ImportItem($"scan-{tag}-{n++}", mail, null, [SystemLabels.Inbox], [], true, MergeOnMessageId: true), labels, default)).Outcome;
        }

        (await Move("one", 7)).Should().Be(ImportOutcome.Imported);
        (await Move("two", 8)).Should().Be(ImportOutcome.Imported);
        (await Move("two", 8, "X-Copy: other folder\r\n")).Should().Be(ImportOutcome.Merged, "the same mail filed twice stays one");
        (await db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == mailbox && m.RfcMessageId == $"scan{tag}@x").Select(m => m.Subject).ToListAsync())
            .Should().BeEquivalentTo(["one " + tag, "two " + tag]);
    }

    [Fact]
    public async Task An_import_does_not_go_past_the_quota()
    {
        // BUG-220: imports added mail past the quota, which only incoming mail checked.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var file = new MemoryStream();
        var body = $"From: a@x.test\r\nSubject: full {tag}\r\nMessage-ID: <f{tag}@x>\r\n\r\nHello\r\n";
        await Mbox.WriteMessageAsync(file, "a@x.test", DateTimeOffset.UtcNow, new MemoryStream(Encoding.UTF8.GetBytes(body)), default);
        using var api = await Client("ngoc@bluemail.test");
        var upload = await UploadAsync("ngoc@bluemail.test", $"full-{tag}.mbox", file.ToArray());
        var (_, _, mailbox) = await Who("ngoc@bluemail.test");
        var quota = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox).Select(m => m.QuotaBytes).SingleAsync());
        try
        {
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox).ExecuteUpdateAsync(x => x.SetProperty(m => m.QuotaBytes, 1L)));
            var id = (await Data(await api.PostAsJsonAsync("/api/v1/me/imports/file", new { uploadId = upload }))).GetGuid();
            var job = await WaitJob(api, "/api/v1/me/imports", id);
            job.GetProperty("imported").GetInt32().Should().Be(0);
            (await Db(db => db.ImportErrors.IgnoreQueryFilters().Where(e => e.JobId == id).Select(e => e.Code).ToListAsync())).Should().Equal("mailbox_full");
            (await Db(db => db.Messages.IgnoreQueryFilters().AnyAsync(m => m.MailboxId == mailbox && m.Subject == "full " + tag))).Should().BeFalse();
        }
        finally
        {
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox).ExecuteUpdateAsync(x => x.SetProperty(m => m.QuotaBytes, quota)));
        }
    }

    [Fact]
    public async Task An_import_keeps_a_bounded_number_of_error_rows_but_counts_every_failure()
    {
        // BUG-368: one row per failed message, without end: a source (or a full mailbox) failing every message filled the table.
        var max = BlueMail.Application.Features.Migration.ImportLimits.MaxStoredErrors;
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var file = new MemoryStream();
        for (var i = 0; i <= max + 4; i++)
        {
            await Mbox.WriteMessageAsync(file, "a@x.test", DateTimeOffset.UtcNow,
                new MemoryStream(Encoding.UTF8.GetBytes($"From: a@x.test\r\nSubject: many {tag} {i}\r\nMessage-ID: <n{i}.{tag}@x>\r\n\r\nHello\r\n")), default);
        }

        using var api = await Client("ngoc@bluemail.test");
        var upload = await UploadAsync("ngoc@bluemail.test", $"many-{tag}.mbox", file.ToArray());
        var (_, _, mailbox) = await Who("ngoc@bluemail.test");
        var quota = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox).Select(m => m.QuotaBytes).SingleAsync());
        try
        {
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox).ExecuteUpdateAsync(x => x.SetProperty(m => m.QuotaBytes, 1L)));
            var id = (await Data(await api.PostAsJsonAsync("/api/v1/me/imports/file", new { uploadId = upload }))).GetGuid();
            var job = await WaitJob(api, "/api/v1/me/imports", id);
            job.GetProperty("failed").GetInt32().Should().Be(max + 5, "the count stays exact");
            (await Db(db => db.ImportErrors.IgnoreQueryFilters().CountAsync(e => e.JobId == id))).Should().Be(max);
        }
        finally
        {
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox).ExecuteUpdateAsync(x => x.SetProperty(m => m.QuotaBytes, quota)));
        }
    }

    [Fact]
    public async Task Copies_of_one_message_record_a_bounded_number_of_source_keys()
    {
        // BUG-369: a copy of a message already imported is merged (no quota) yet recorded under its own source key: a source
        // offering one message at any number of positions or UIDs grew migration.imported_messages without end.
        var max = BlueMail.Application.Features.Migration.ImportLimits.MaxKeysPerMessage;
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var file = new MemoryStream();
        for (var i = 0; i < max + 10; i++)
        {
            await Mbox.WriteMessageAsync(file, "a@x.test", DateTimeOffset.UtcNow,
                new MemoryStream(Encoding.UTF8.GetBytes($"From: a@x.test\r\nSubject: copies {tag}\r\nMessage-ID: <c{tag}@x>\r\n\r\nHello\r\n")), default);
        }

        using var api = await Client("ngoc@bluemail.test");
        var upload = await UploadAsync("ngoc@bluemail.test", $"copies-{tag}.mbox", file.ToArray());
        var id = (await Data(await api.PostAsJsonAsync("/api/v1/me/imports/file", new { uploadId = upload }))).GetGuid();
        var job = await WaitJob(api, "/api/v1/me/imports", id);
        (job.GetProperty("status").GetString(), job.GetProperty("failed").GetInt32()).Should().Be(("DONE", 0));
        var (_, _, mailbox) = await Who("ngoc@bluemail.test");
        var message = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == mailbox && m.Subject == "copies " + tag).Select(m => m.Id).SingleAsync());
        (await Db(db => db.ImportedMessages.IgnoreQueryFilters().CountAsync(x => x.MessageId == message))).Should().Be(max);
    }

    [Fact]
    public async Task File_imports_count_against_the_persons_hourly_import_tries()
    {
        // BUG-367: only IMAP imports took a try; one small upload started import jobs (and audit rows) without end.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var file = new MemoryStream();
        await Mbox.WriteMessageAsync(file, "a@x.test", DateTimeOffset.UtcNow,
            new MemoryStream(Encoding.UTF8.GetBytes($"From: a@x.test\r\nSubject: tries {tag}\r\nMessage-ID: <t{tag}@x>\r\n\r\nHello\r\n")), default);
        using var api = await Client("ngoc@bluemail.test");
        var upload = await UploadAsync("ngoc@bluemail.test", $"tries-{tag}.mbox", file.ToArray());
        var (tenant, user, _) = await Who("ngoc@bluemail.test");
        var valkey = stack.Api.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        var key = $"bm:budget:imaptry:{tenant:N}:{user:N}:{DateTimeOffset.UtcNow:yyyyMMddHH}";
        try
        {
            await valkey.StringSetAsync(key, BlueMail.Application.Features.Migration.ImportTries.MaxPerHour, TimeSpan.FromHours(2));
            (await api.PostAsJsonAsync("/api/v1/me/imports/file", new { uploadId = upload })).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await Db(db => db.ImportJobs.IgnoreQueryFilters().AnyAsync(j => j.UploadId == upload))).Should().BeFalse();
        }
        finally
        {
            await valkey.KeyDeleteAsync(key);
        }
    }

    private async Task<Guid> DeliverAsync(string email, string subject, DateTimeOffset received, params string[] labels)
    {
        var (tenant, _, mailbox) = await Who(email);
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var raw = Encoding.UTF8.GetBytes($"From: x@doitac.test\r\nTo: {email}\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid():N}@t>\r\n\r\nbody\r\n");
        var facts = MessageFacts.Extract(MimeMessage.Parse(raw), new MemoryStream(raw));
        return (await store.DeliverAsync(new DeliveryRequest(tenant, new MemoryStream(raw), facts, [new MailboxDelivery(mailbox, labels)], received)))[0].MessageId;
    }

    private async Task DeleteForeverAsync(string email, Guid id)
    {
        var (tenant, _, mailbox) = await Who(email);
        await using var scope = stack.ApiScope();
        await scope.ServiceProvider.GetRequiredService<PgMailStore>().ApplyAsync(PgMailStore.SystemAccess(tenant, mailbox), [id], new MessageChange { Expunge = true });
    }

    private async Task<(DateTimeOffset? Deleted, DateTimeOffset? Expunged, int Holds)> State(Guid id) =>
        await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == id).Select(m => new ValueTuple<DateTimeOffset?, DateTimeOffset?, int>(m.DeletedAt, m.ExpungedAt, m.LegalHoldCount)).SingleAsync());

    [Fact]
    public async Task Legal_hold_keeps_deleted_mail_for_compliance_until_released()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        using var user = await Client("mei@bluemail.test");
        (await user.GetAsync("/api/v1/admin/compliance/holds")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var (_, mei, _) = await Who("mei@bluemail.test");

        var before = await DeliverAsync("mei@bluemail.test", "trước " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        var hold = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/holds", new { name = "Vụ việc " + tag, scope = "USER", userId = mei, reason = "Kiện tụng" })))
            .GetGuid();
        var after = await DeliverAsync("mei@bluemail.test", "sau " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        (await State(before)).Holds.Should().Be(1, "existing mail is recomputed");
        (await State(after)).Holds.Should().Be(1, "new mail is held from the moment it arrives");

        await DeleteForeverAsync("mei@bluemail.test", after);
        var s = await State(after);
        (s.Deleted is not null, s.Expunged is null).Should().Be((true, true), "gone for the user, kept for compliance");
        var found = await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/ediscovery/search", new { query = "subject:" + tag }));
        found.GetProperty("items").EnumerateArray().Should().Contain(i => i.GetProperty("hiddenFromUser").GetBoolean() && i.GetProperty("held").GetBoolean());
        (await Db(db => db.AuditLogs.IgnoreQueryFilters().Where(a => a.Action == "compliance.ediscovery.search").Select(a => a.NewValue).ToListAsync()))
            .Should().Contain(v => v!.Contains(tag), "every eDiscovery search is audited");

        // Released: the next housekeeping pass removes it for good.
        (await admin.PostAsync($"/api/v1/admin/compliance/holds/{hold}/release", null)).EnsureSuccessStatusCode();
        (await State(after)).Holds.Should().Be(0);
        await stack.Api.Services.GetRequiredService<ComplianceWorker>().HousekeepingAsync(default);
        (await State(after)).Expunged.Should().NotBeNull();
        (await State(before)).Expunged.Should().BeNull("not deleted by the user");

        // Query holds cover what matched when they were placed.
        var q = await DeliverAsync("mei@bluemail.test", "hợp đồng " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        var qh = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/holds", new { name = "Q " + tag, scope = "QUERY", query = "subject:\"hợp đồng " + tag + "\"" })))
            .GetGuid();
        (await Db(db => db.LegalHolds.IgnoreQueryFilters().Where(h => h.Id == qh).Select(h => h.Matched).SingleAsync())).Should().Be(1);
        (await State(q)).Holds.Should().Be(1);
        (await admin.PostAsJsonAsync("/api/v1/admin/compliance/holds", new { name = "bad", scope = "QUERY", query = "from:(" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_replaced_draft_is_found_as_a_draft_and_not_as_mail_somebody_deleted()
    {
        // BUG-1041: BlueMail hides a draft's earlier version at every save; eDiscovery said "deleted by the user" of each.
        var tag = "nhap" + Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        using var user = await Client("mei@bluemail.test");
        var (_, mei, _) = await Who("mei@bluemail.test");
        var hold = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/holds", new { name = "Nháp " + tag, scope = "USER", userId = mei, reason = "Kiện tụng" })))
            .GetGuid();
        try
        {
            object State(string html) => new { from = "mei@bluemail.test", to = new[] { new { address = "an@doitac.test" } }, subject = tag, html };
            var first = await Data(await user.PostAsJsonAsync("/api/v1/mail/drafts", new { state = State("<p>một</p>") }));
            var draftId = first.GetProperty("id").GetGuid();
            var second = await Data(await user.PostAsJsonAsync("/api/v1/mail/drafts", new { draftId, version = first.GetProperty("version").GetInt32(), state = State("<p>hai</p>") }));
            var thrownAway = await DeliverAsync("mei@bluemail.test", tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
            await DeleteForeverAsync("mei@bluemail.test", thrownAway);

            var items = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/ediscovery/search", new { query = "subject:" + tag }))).GetProperty("items")
                .EnumerateArray().ToDictionary(i => i.GetProperty("messageId").GetGuid(), i => (Hidden: i.GetProperty("hiddenFromUser").GetBoolean(), Draft: i.GetProperty("draft").GetBoolean()));
            items[first.GetProperty("messageId").GetGuid()].Should().Be((true, true));
            items[second.GetProperty("messageId").GetGuid()].Should().Be((false, true));
            items[thrownAway].Should().Be((true, false));
            (await user.DeleteAsync($"/api/v1/mail/drafts/{draftId}")).EnsureSuccessStatusCode();
        }
        finally
        {
            (await admin.PostAsync($"/api/v1/admin/compliance/holds/{hold}/release", null)).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task A_legal_hold_is_placed_and_released_whole_or_not_at_all()
    {
        // BUG-521: the hold was stored first and its messages marked after: when that failed it was listed as active, protected nothing,
        // and nobody had recorded it. A release that failed could not be asked for again.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        var id = await DeliverAsync("mei@bluemail.test", "chứng cứ " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        var refuse = $"""
            CREATE FUNCTION mail.hold_{tag}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$;
            CREATE TRIGGER hold_{tag} BEFORE UPDATE ON mail.messages FOR EACH ROW
                WHEN (NEW.id = '{id}' AND NEW.legal_hold_count IS DISTINCT FROM OLD.legal_hold_count) EXECUTE FUNCTION mail.hold_{tag}();
            """;
        var allow = $"DROP TRIGGER hold_{tag} ON mail.messages; DROP FUNCTION mail.hold_{tag}();";
        Task<HttpResponseMessage> Create() => admin.PostAsJsonAsync("/api/v1/admin/compliance/holds", new { name = "Vụ " + tag, scope = "QUERY", query = "subject:" + tag });

        await stack.SqlAsync(refuse);
        try
        {
            (await Create()).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            (await Db(db => db.LegalHolds.IgnoreQueryFilters().CountAsync(h => h.Name == "Vụ " + tag))).Should().Be(0, "a hold that protects nothing is not listed as one");
        }
        finally
        {
            await stack.SqlAsync(allow);
        }

        var hold = (await Data(await Create())).GetGuid();
        (await State(id)).Holds.Should().Be(1);

        await stack.SqlAsync(refuse);
        try
        {
            (await admin.PostAsync($"/api/v1/admin/compliance/holds/{hold}/release", null)).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        }
        finally
        {
            await stack.SqlAsync(allow);
        }

        (await admin.PostAsync($"/api/v1/admin/compliance/holds/{hold}/release", null)).StatusCode.Should().Be(HttpStatusCode.OK, "it was not released yet");
        (await State(id)).Holds.Should().Be(0);
        (await Db(db => db.AuditLogs.IgnoreQueryFilters().Where(a => a.EntityId == hold.ToString()).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync()))
            .Should().Equal("compliance.hold.create", "compliance.hold.release");
    }

    [Fact]
    public async Task Nothing_of_a_failed_export_or_a_deleted_upload_stays_in_storage()
    {
        // BUG-524: the parts of an export that failed after storing them, and those of an upload whose deletion was cut off, were kept for ever.
        var s3 = stack.Api.Services.GetRequiredService<Amazon.S3.IAmazonS3>();
        async Task<int> Stored(string bucket, string prefix) =>
            ((await s3.ListObjectsV2Async(new Amazon.S3.Model.ListObjectsV2Request { BucketName = bucket, Prefix = prefix })).S3Objects ?? []).Count;

        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        await DeliverAsync("hoa@bluemail.test", "dở dang " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        var tenant = (await Who("hoa@bluemail.test")).Item1;
        await stack.SqlAsync($"""
            CREATE FUNCTION compliance.done_{tag}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$;
            CREATE TRIGGER done_{tag} BEFORE UPDATE ON compliance.data_exports FOR EACH ROW
                WHEN (NEW.status = 'DONE' AND NEW.query LIKE '%{tag}%') EXECUTE FUNCTION compliance.done_{tag}();
            """);
        Guid export;
        try
        {
            export = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/ediscovery/export", new { query = "subject:" + tag, format = "MBOX" }))).GetGuid();
            (await WaitJob(admin, "/api/v1/admin/compliance/exports", export)).GetProperty("status").GetString().Should().Be("FAILED");
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER done_{tag} ON compliance.data_exports; DROP FUNCTION compliance.done_{tag}();");
        }

        var upload = new Domain.Mail.Upload
        {
            Id = Guid.NewGuid(), TenantId = tenant, UserId = (await Who("hoa@bluemail.test")).Item2, FileName = "x.txt", Length = 3, Offset = 3, Chunks = 1,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), DeletedAt = DateTimeOffset.UtcNow, ScanStatus = "Clean",
        };
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<UploadStore>().PutChunkAsync(tenant, upload.Id, 0, [1, 2, 3], default);
        }

        await Db(async db =>
        {
            db.Uploads.Add(upload);
            return await db.SaveChangesAsync();
        });
        (await Stored(UploadStore.Bucket, $"u/{tenant:N}/{upload.Id:N}/")).Should().Be(1);

        await stack.Api.Services.GetRequiredService<ComplianceWorker>().HousekeepingAsync(default);
        await stack.Api.Services.GetRequiredService<Application.Jobs.PeriodicJobs>().CollectUploadsAsync(default);
        (await Stored("bm-exports", $"x/{tenant:N}/{export:N}/"), await Stored(UploadStore.Bucket, $"u/{tenant:N}/{upload.Id:N}/")).Should().Be((0, 0));
    }

    [Fact]
    public async Task What_was_changed_is_audited_also_when_the_caller_went_away()
    {
        // BUG-522: the audit row is written after the change is stored, with the request's token: closing the page in between left no record.
        var id = Guid.NewGuid().ToString();
        await using var scope = stack.ApiScope();
        await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Audit.AuditWriter>()
            .WriteAsync(new BlueMail.Infrastructure.Audit.AuditEntry("test.gone", BlueMail.Domain.Audit.AuditResult.Success, EntityId: id), new CancellationToken(canceled: true));
        (await Db(db => db.AuditLogs.IgnoreQueryFilters().CountAsync(a => a.EntityId == id))).Should().Be(1);
    }

    [Fact]
    public async Task Retention_keep_minimum_and_delete_after()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        var keep = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/retention", new { name = "Giữ 30 ngày", action = "KEEP_MIN", days = 30, isEnabled = true })))
            .GetGuid();
        (await admin.PostAsJsonAsync("/api/v1/admin/compliance/retention", new { name = "x", action = "KEEP_MIN", days = 30, query = "from:a", isEnabled = true }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        try
        {
            var recent = await DeliverAsync("tuan@bluemail.test", "mới " + tag, DateTimeOffset.UtcNow, SystemLabels.Trash);
            await DeleteForeverAsync("tuan@bluemail.test", recent);
            (await State(recent)).Should().Match<(DateTimeOffset? Deleted, DateTimeOffset? Expunged, int Holds)>(x => x.Deleted != null && x.Expunged == null,
                "younger than the minimum: only hidden");
            var old = await DeliverAsync("tuan@bluemail.test", "cũ " + tag, DateTimeOffset.UtcNow.AddDays(-40), SystemLabels.Trash);
            await DeleteForeverAsync("tuan@bluemail.test", old);
            (await State(old)).Expunged.Should().NotBeNull();
        }
        finally
        {
            (await admin.DeleteAsync($"/api/v1/admin/compliance/retention/{keep}")).EnsureSuccessStatusCode();
        }

        var ancient = await DeliverAsync("tuan@bluemail.test", "lưu trữ " + tag, DateTimeOffset.UtcNow.AddDays(-400), SystemLabels.Inbox);
        var fresh = await DeliverAsync("tuan@bluemail.test", "lưu trữ " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        var rule = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/retention",
            new { name = "Xoá sau 1 năm", action = "DELETE_AFTER", days = 365, query = "subject:" + tag, isEnabled = true }))).GetGuid();
        // BUG-499: a rule that failed (here: the database refuses one mailbox) ended the run, and with it every other rule's.
        var stuck = await DeliverAsync("mei@bluemail.test", "kẹt s" + tag, DateTimeOffset.UtcNow.AddDays(-400), SystemLabels.Inbox);
        var stuckRule = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/retention",
            new { name = "Kẹt", action = "DELETE_AFTER", days = 365, query = "subject:s" + tag, isEnabled = true }))).GetGuid();
        await Db(db => db.RetentionRules.IgnoreQueryFilters().Where(r => r.Id == stuckRule).ExecuteUpdateAsync(r => r.SetProperty(x => x.CreatedAt, DateTimeOffset.UtcNow.AddDays(-1))));
        await using (await stack.RefuseWritesAsync((await Who("mei@bluemail.test")).Mailbox))
        {
            await stack.Api.Services.GetRequiredService<ComplianceWorker>().HousekeepingAsync(default);
        }

        (await State(stuck)).Expunged.Should().BeNull();
        (await admin.DeleteAsync($"/api/v1/admin/compliance/retention/{stuckRule}")).EnsureSuccessStatusCode();
        (await State(ancient)).Expunged.Should().NotBeNull();
        (await State(fresh)).Expunged.Should().BeNull();
        (await Data(await admin.GetAsync("/api/v1/admin/compliance/retention"))).EnumerateArray()
            .Single(r => r.GetProperty("id").GetGuid() == rule).GetProperty("lastRunDeleted").GetInt32().Should().Be(1);
        await admin.DeleteAsync($"/api/v1/admin/compliance/retention/{rule}");
    }

    [Fact]
    public async Task Released_mail_that_cannot_be_removed_keeps_no_expired_export_and_nobody_elses_mail()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (tenant, user, stuckMailbox) = await Who("mei@bluemail.test");
        var stuck = await DeliverAsync("mei@bluemail.test", "kẹt " + tag, DateTimeOffset.UtcNow.AddDays(-400), SystemLabels.Inbox);
        var other = await DeliverAsync("hoa@bluemail.test", "đi " + tag, DateTimeOffset.UtcNow.AddDays(-400), SystemLabels.Inbox);
        var export = new Domain.Compliance.DataExport
        {
            Id = Guid.NewGuid(), TenantId = tenant, Kind = Domain.Compliance.ExportKind.UserData, RequestedBy = user, SubjectUserId = user, Chunks = 1,
            Status = Domain.Compliance.JobStatus.Done, CreatedAt = DateTimeOffset.UtcNow.AddDays(-8), ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1),
        };
        await Db(async db =>
        {
            db.DataExports.Add(export);
            await db.SaveChangesAsync();
            // Hidden for a hold or KEEP_MIN that is over now.
            return await db.Messages.IgnoreQueryFilters().Where(m => m.Id == stuck || m.Id == other).ExecuteUpdateAsync(m => m.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow));
        });
        await stack.SqlAsync($"""
            CREATE FUNCTION mail.stuck_{tag}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$;
            CREATE TRIGGER stuck_{tag} BEFORE UPDATE ON mail.messages FOR EACH ROW
                WHEN (NEW.expunged_at IS NOT NULL AND NEW.mailbox_id = '{stuckMailbox}') EXECUTE FUNCTION mail.stuck_{tag}();
            """);
        try
        {
            await stack.Api.Services.GetRequiredService<ComplianceWorker>().HousekeepingAsync(default);
        }
        catch (Exception ex) when (ex is Npgsql.PostgresException)
        {
            // The checks below say what it kept from happening.
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER stuck_{tag} ON mail.messages; DROP FUNCTION mail.stuck_{tag}();");
        }

        using var all = new FluentAssertions.Execution.AssertionScope();
        (await State(other)).Expunged.Should().NotBeNull("another mailbox's mail");
        (await Db(db => db.DataExports.IgnoreQueryFilters().Where(e => e.Id == export.Id).Select(e => e.Chunks).SingleAsync())).Should().Be(0, "the export expired");
        (await State(stuck)).Expunged.Should().BeNull();
    }

    [Fact]
    public async Task An_export_that_takes_longer_than_its_lease_stays_the_workers_own()
    {
        var (tenant, user, _) = await Who("hoa@bluemail.test");
        var lease = TimeSpan.FromSeconds(3);
        using var worker = new ComplianceWorker(stack.Api.Services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ComplianceWorker>.Instance) { Lease = lease };
        for (var attempt = 0; ; attempt++)
        {
            attempt.Should().BeLessThan(10, "this worker gets an export before the test host's own does");
            var id = Guid.NewGuid();
            await using var c = new Npgsql.NpgsqlConnection(stack.ConnectionString);
            await c.OpenAsync();
            await using var tx = await c.BeginTransactionAsync();
            // The export waits for the contacts, as it would for slow storage.
            await using (var cmd = new Npgsql.NpgsqlCommand("LOCK TABLE contact.contacts IN ACCESS EXCLUSIVE MODE", c, tx))
            {
                await cmd.ExecuteNonQueryAsync();
            }

            await Db(async db =>
            {
                db.DataExports.Add(new Domain.Compliance.DataExport
                {
                    Id = id, TenantId = tenant, Kind = Domain.Compliance.ExportKind.UserData, RequestedBy = user, SubjectUserId = user,
                    Status = Domain.Compliance.JobStatus.Queued, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                });
                return await db.SaveChangesAsync();
            });
            var run = worker.RunExportOnceAsync(default);
            await Task.Delay(1000);
            var mine = await Db(db => db.DataExports.IgnoreQueryFilters().AnyAsync(e => e.Id == id && e.LockedUntil < DateTimeOffset.UtcNow + lease));
            if (mine)
            {
                await Task.Delay(lease * 2);
                (await Db(db => db.DataExports.IgnoreQueryFilters().Where(e => e.Id == id).Select(e => e.LockedUntil).SingleAsync()))
                    .Should().BeAfter(DateTimeOffset.UtcNow).And.BeBefore(DateTimeOffset.UtcNow + (lease * 2), "it was renewed by this worker, not taken by the test host's own");
            }

            await tx.RollbackAsync();
            await run;
            if (mine)
            {
                return;
            }
        }
    }

    [Fact]
    public async Task A_second_run_of_an_export_that_ends_later_keeps_the_finished_ones_files()
    {
        // A worker that lost its lease (a long upload) while another built the same export: the later one found it done and removed its files.
        var s3 = stack.Api.Services.GetRequiredService<Amazon.S3.IAmazonS3>();
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        await DeliverAsync("hoa@bluemail.test", "hai lần " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        var tenant = (await Who("hoa@bluemail.test")).Item1;
        // The other worker finishes while this one uploads.
        await stack.SqlAsync($"""
            CREATE FUNCTION compliance.twice_{tag}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN
                NEW.status := 'DONE'; NEW.finished_at := now(); NEW.expires_at := now() + interval '7 days'; RETURN NEW; END $f$;
            CREATE TRIGGER twice_{tag} BEFORE UPDATE ON compliance.data_exports FOR EACH ROW
                WHEN (OLD.chunks = 0 AND NEW.chunks = 1 AND NEW.query LIKE '%{tag}%') EXECUTE FUNCTION compliance.twice_{tag}();
            """);
        Guid export;
        try
        {
            export = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/ediscovery/export", new { query = "subject:" + tag, format = "MBOX" }))).GetGuid();
            (await WaitJob(admin, "/api/v1/admin/compliance/exports", export)).GetProperty("status").GetString().Should().Be("DONE");
            await Task.Delay(3000); // the end of this run, whichever worker of the test host has it
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER twice_{tag} ON compliance.data_exports; DROP FUNCTION compliance.twice_{tag}();");
        }

        ((await s3.ListObjectsV2Async(new Amazon.S3.Model.ListObjectsV2Request { BucketName = "bm-exports", Prefix = $"x/{tenant:N}/{export:N}/" })).S3Objects ?? [])
            .Should().NotBeEmpty("the export can still be downloaded");
    }

    [Fact]
    public async Task A_rule_whose_words_look_for_nothing_or_that_says_me_deletes_nothing()
    {
        // BUG-571: "***" (or an emoji) matched every message; BUG-572: an organisation has no "me", so "-from:me" did as well.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        var tenant = (await Who("lan@bluemail.test")).Tenant;
        var old = await DeliverAsync("hoa@bluemail.test", "cũ " + tag, DateTimeOffset.UtcNow.AddDays(-4000), SystemLabels.Inbox);
        string[] queries = ["***", "-from:me", "subject:x OR deliveredto:me"];
        using (new FluentAssertions.Execution.AssertionScope())
        {
            foreach (var query in queries)
            {
                var code = query == "***" ? "search_no_words" : "search_no_me";
                foreach (var (url, body) in new (string, object)[]
                         {
                             ("retention", new { name = "R " + tag, action = "DELETE_AFTER", days = 3650, query, isEnabled = false }),
                             ("holds", new { name = "H " + tag, scope = "QUERY", query }),
                             ("ediscovery/search", new { query }),
                             ("ediscovery/export", new { query, format = "EML" }),
                         })
                {
                    var r = await admin.PostAsJsonAsync("/api/v1/admin/compliance/" + url, body);
                    r.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{url} {query}");
                    (await r.Content.ReadAsStringAsync()).Should().Contain(code, $"{url} {query}");
                }
            }
        }

        // One saved before is left out, not run on everything.
        var rules = queries.Select(q => new RetentionRule { Id = Guid.NewGuid(), TenantId = tenant, Name = "Cũ " + tag, Action = RetentionAction.DeleteAfter, Days = 3650, Query = q, IsEnabled = true }).ToList();
        var ids = rules.Select(r => r.Id).ToList();
        await Db(async db =>
        {
            db.RetentionRules.AddRange(rules);
            return await db.SaveChangesAsync();
        });
        try
        {
            await stack.Api.Services.GetRequiredService<ComplianceWorker>().HousekeepingAsync(default);
            (await State(old)).Expunged.Should().BeNull();
        }
        finally
        {
            await Db(db => db.RetentionRules.IgnoreQueryFilters().Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync());
        }
    }

    private static async Task<byte[]> DownloadAsync(HttpClient api, Guid exportId)
    {
        var link = (await Data(await api.PostAsync($"/api/v1/exports/{exportId}/link", null))).GetString()!;
        var anonymous = api.BaseAddress is null ? throw new InvalidOperationException() : new HttpClient { BaseAddress = api.BaseAddress };
        var r = await api.GetAsync(link);
        r.EnsureSuccessStatusCode();
        r.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        anonymous.Dispose();
        return await r.Content.ReadAsByteArrayAsync();
    }

    [Fact]
    public async Task A_persons_export_has_their_snoozed_mail_calendar_tasks_and_templates()
    {
        // BUG-568: mail whose only labels have no file of their own (snoozed, a category) was in no file, and nothing said so.
        // BUG-569: "download my data" and the organisation's export left out the calendar, the tasks and most of what the person set up.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"export-{tag}@bluemail.test";
        var tenant = (await Who("lan@bluemail.test")).Tenant;
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        var user = (await Who(email)).User;
        await DeliverAsync(email, "tạm ẩn " + tag, DateTimeOffset.UtcNow, SystemLabels.Snoozed);
        await DeliverAsync(email, "phân loại " + tag, DateTimeOffset.UtcNow, SystemLabels.CategoryPromotions);
        await DeliverAsync(email, "hộp thư " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox, SystemLabels.CategoryPrimary);
        var mailbox = (await Who(email)).Mailbox;
        await Db(async db =>
        {
            // BUG-705: a filter under a label of its own, and a message read, starred and answered.
            var work = new Label { Id = Guid.NewGuid(), TenantId = tenant, MailboxId = mailbox, Name = "Việc" };
            var bills = new Label { Id = Guid.NewGuid(), TenantId = tenant, MailboxId = mailbox, Name = "Hoá đơn", ParentId = work.Id };
            db.Labels.AddRange(work, bills);
            db.Filters.Add(new MailFilter
            {
                Id = Guid.NewGuid(), TenantId = tenant, UserId = user, MailboxId = mailbox, SortOrder = 1, Criteria = "from:ketoan@x.test",
                Actions = new BlueMail.Application.Features.Rules.FilterActions { LabelIds = [bills.Id] }.ToJson(), CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == mailbox && m.Subject == "hộp thư " + tag)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Seen, true).SetProperty(m => m.Flagged, true).SetProperty(m => m.Answered, true));
            await db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == mailbox && m.Subject != "hộp thư " + tag).ExecuteUpdateAsync(s => s.SetProperty(m => m.Seen, false));
            db.CalendarItems.Add(new BlueMail.Domain.Calendar.CalendarItem
            {
                Id = Guid.NewGuid(), TenantId = tenant, UserId = user, Uid = "a-" + tag, Summary = "Họp " + tag, Description = "Riêng tư", Private = true, TimeZone = "Asia/Ho_Chi_Minh",
                StartAt = DateTimeOffset.UtcNow, EndAt = DateTimeOffset.UtcNow.AddHours(1), RecurrenceRule = "FREQ=WEEKLY;COUNT=3", OrganizerEmail = email, IsOrganizer = true,
                Attendees = """[{"name":"Bình","address":"binh@x.test","response":"ACCEPTED"}]""",
            });
            db.CalendarItems.Add(new BlueMail.Domain.Calendar.CalendarItem
            {
                Id = Guid.NewGuid(), TenantId = tenant, UserId = user, Uid = "b-" + tag, Summary = "Đã huỷ " + tag, TimeZone = "Asia/Ho_Chi_Minh", Status = "CANCELLED",
                StartAt = DateTimeOffset.UtcNow, EndAt = DateTimeOffset.UtcNow.AddHours(1), RecurrenceRule = "FREQ=DAILY;COUNT=2",
            });
            db.Tasks.Add(new BlueMail.Domain.Calendar.TaskItem { Id = Guid.NewGuid(), TenantId = tenant, UserId = user, Title = "Việc " + tag, Notes = "ghi chú", StartDate = new DateOnly(2027, 1, 3), DueDate = new DateOnly(2027, 1, 5), Status = "WAITING", PercentComplete = 40 });
            db.Templates.Add(new MailTemplate { Id = Guid.NewGuid(), TenantId = tenant, UserId = user, Name = "Mẫu " + tag, Subject = "s", Html = "<p>x</p>" });
            db.BlockedSenders.Add(new BlockedSender { Id = Guid.NewGuid(), TenantId = tenant, UserId = user, AddressOrDomain = tag + ".test" });
            return await db.SaveChangesAsync();
        });

        var id = (await Data(await api.PostAsync("/api/v1/me/export", null))).GetGuid();
        var job = await WaitJob(api, "/api/v1/me/exports", id);
        job.GetProperty("status").GetString().Should().Be("DONE", job.ToString());
        using var zip = new ZipArchive(new MemoryStream(await DownloadAsync(api, id)));
        async Task<string> Text(string name) => zip.GetEntry(name) is { } e ? await new StreamReader(e.Open()).ReadToEndAsync() : "";
        var archive = MimeSubjects(await Text("mail/Archive.mbox"));
        using (new FluentAssertions.Execution.AssertionScope())
        {
            archive.Should().BeEquivalentTo(["tạm ẩn " + tag, "phân loại " + tag], "mail in the inbox is in its file only");
            var calendar = await Text("calendar.ics");
            calendar.Should().Contain("SUMMARY:Họp " + tag).And.Contain("DESCRIPTION:Riêng tư").And.Contain("binh@x.test").And.Contain("RRULE:FREQ=WEEKLY;COUNT=3")
                .And.Contain("STATUS:CANCELLED");
            calendar.Split("BEGIN:VTIMEZONE").Should().HaveCount(2, "a zone is written once");
            calendar.Split("BEGIN:VEVENT").Should().HaveCount(3);
            (await Text("tasks.json")).Should().Contain("Việc " + tag).And.Contain("ghi chú").And.Contain("2027-01-05")
                .And.Contain("2027-01-03").And.Contain("WAITING").And.Contain("\"percentComplete\": 40");
            (await Text("filters.xml")).Should().Contain("Việc/Hoá đơn").And.Contain("ketoan@x.test");
            await using var inbox = zip.GetEntry("mail/INBOX.mbox")!.Open();
            await foreach (var e in Mbox.ReadAsync(inbox, 1_000_000))
            {
                var state = BlueMail.Application.Features.Migration.ImportMapping.MboxState(MimeMessage.Parse(e.Content));
                (state.Seen, state.Flagged, state.Answered).Should().Be((true, true, true));
            }

            (await Text("mail/Archive.mbox")).Split("\nStatus: O\n").Should().HaveCount(3, "both messages there are unread");
            (await Text("settings.json")).Should().Contain("Mẫu " + tag).And.Contain(tag + ".test");
        }
    }

    private static List<string> MimeSubjects(string mbox) =>
        mbox.Split('\n').Where(l => l.StartsWith("Subject: ", StringComparison.Ordinal)).Select(l => l["Subject: ".Length..].TrimEnd('\r')).ToList();

    [Fact]
    public async Task Exporting_a_large_message_does_not_read_it_into_memory()
    {
        // BUG-282: each exported message was read into a MemoryStream and copied once more for its hash (3 copies of messages of up
        // to 150 MB, in a worker of 384 MB).
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        var (tenant, _, mailbox) = await Who("hoa@bluemail.test");
        await using (var scope = stack.ApiScope())
        {
            var line = new string('x', 998) + "\r\n";
            var raw = Encoding.ASCII.GetBytes($"From: x@doitac.test\r\nTo: hoa@bluemail.test\r\nSubject: lớn {tag}\r\nMessage-ID: <{Guid.NewGuid():N}@t>\r\n\r\n"
                                              + string.Concat(Enumerable.Repeat(line, 30_000)));
            var facts = MessageFacts.Extract(MimeMessage.Parse(raw), new MemoryStream(raw));
            await scope.ServiceProvider.GetRequiredService<PgMailStore>()
                .DeliverAsync(new DeliveryRequest(tenant, new MemoryStream(raw), facts, [new MailboxDelivery(mailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow));
        }

        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/ediscovery/export", new { query = "subject:" + tag, format = "EML" }))).GetGuid();
        var job = await WaitJob(admin, "/api/v1/admin/compliance/exports", id);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        job.GetProperty("status").GetString().Should().Be("DONE", job.ToString());
        allocated.Should().BeLessThan(50L * 1024 * 1024, "the 30 MB message goes through a temporary file");
    }

    [Fact]
    public async Task A_host_longer_than_a_name_can_be_is_that_rows_error_in_an_import_list()
    {
        using var admin = await Client("lan@bluemail.test");
        var host = string.Join('.', Enumerable.Repeat("abcdefghi", 30)); // 299 characters
        using var form = new MultipartFormDataContent { { new StringContent($"email,host,port,username,password\nhoa@bluemail.test,{host},993,hoa,x\n"), "file", "people.csv" } };
        var result = await Data(await admin.PostAsync("/api/v1/admin/imports/batch", form));
        result.GetProperty("created").GetInt32().Should().Be(0);
        result.GetProperty("errors").EnumerateArray().Should().NotBeEmpty().And.OnlyContain(e => e.GetProperty("row").GetInt32() == 1 && e.GetProperty("field").GetString() == "host");
    }

    [Fact]
    public async Task Who_cancelled_a_persons_import_is_in_the_audit_log()
    {
        using var admin = await Client("lan@bluemail.test");
        var (tenant, hoa, _) = await Who("hoa@bluemail.test");
        var job = Guid.NewGuid();
        await Db(async db =>
        {
            // Running somewhere else: the API's own worker leaves it alone.
            db.ImportJobs.Add(new Domain.Migration.ImportJob
            {
                Id = job, TenantId = tenant, UserId = hoa, RequestedBy = hoa, Source = Domain.Migration.ImportSource.Imap, Host = "imap.x.test", Username = "hoa", Status = JobStatus.Running,
                LockedUntil = DateTimeOffset.UtcNow.AddMinutes(10), CreatedAt = DateTimeOffset.UtcNow,
            });
            return await db.SaveChangesAsync();
        });
        (await admin.PostAsync($"/api/v1/me/imports/{job}/cancel", null)).EnsureSuccessStatusCode();
        (await admin.PostAsync($"/api/v1/me/imports/{job}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var rows = await Db(db => db.AuditLogs.IgnoreQueryFilters().Where(a => a.Action == "import.cancel").Select(a => new { a.ActorEmail, a.EntityId, a.NewValue }).ToListAsync());
        rows.Where(a => a.NewValue!.Contains(job.ToString())).Select(a => (a.ActorEmail, a.EntityId)).Should().Equal(("lan@bluemail.test", hoa.ToString()));
    }

    [Fact]
    public async Task An_export_cancelled_while_it_fails_stays_cancelled()
    {
        var (tenant, lan, _) = await Who("lan@bluemail.test");
        var (id, name) = (Guid.NewGuid(), "cancel_" + Guid.NewGuid().ToString("N")[..12]);
        // Cancelled as soon as a worker takes it (its person is erased at that moment); building it fails.
        await stack.SqlAsync($$"""
            CREATE FUNCTION compliance.{{name}}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN NEW.status := 'CANCELLED'; RETURN NEW; END $f$;
            CREATE TRIGGER {{name}} BEFORE UPDATE ON compliance.data_exports FOR EACH ROW WHEN (NEW.id = '{{id}}' AND NEW.status = 'RUNNING') EXECUTE FUNCTION compliance.{{name}}();
            """);
        try
        {
            await Db(async db =>
            {
                db.DataExports.Add(new DataExport { Id = id, TenantId = tenant, RequestedBy = lan, Kind = ExportKind.EDiscovery, Query = "from:(", Format = "EML", Status = JobStatus.Queued, CreatedAt = DateTimeOffset.UtcNow });
                return await db.SaveChangesAsync();
            });
            var worker = stack.Api.Services.GetRequiredService<ComplianceWorker>();
            var watch = Stopwatch.StartNew();
            while (await Db(db => db.DataExports.IgnoreQueryFilters().AnyAsync(e => e.Id == id && e.StartedAt == null)))
            {
                watch.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(1));
                if (!await worker.RunExportOnceAsync(default))
                {
                    await Task.Delay(100);
                }
            }

            await Task.Delay(1000); // when the API's own worker took it
            (await Db(db => db.DataExports.IgnoreQueryFilters().Where(e => e.Id == id).Select(e => e.Status).SingleAsync())).Should().Be(JobStatus.Cancelled);
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER {name} ON compliance.data_exports; DROP FUNCTION compliance.{name}();");
        }
    }

    [Fact]
    public async Task A_hold_released_by_two_people_at_once_is_released_once()
    {
        using var admin = await Client("lan@bluemail.test");
        var (_, hoa, _) = await Who("hoa@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var hold = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/holds", new { name = "Twice " + tag, scope = "USER", userId = hoa, reason = "x" }))).GetGuid();
        // Slow enough that every request has read the hold before the first one is done.
        await stack.SqlAsync($$"""
            CREATE FUNCTION compliance.slow_{{tag}}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN PERFORM pg_sleep(1); RETURN NEW; END $f$;
            CREATE TRIGGER slow_{{tag}} BEFORE UPDATE ON compliance.legal_holds FOR EACH ROW WHEN (NEW.id = '{{hold}}') EXECUTE FUNCTION compliance.slow_{{tag}}();
            """);
        try
        {
            var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(async () => (int)(await admin.PostAsync($"/api/v1/admin/compliance/holds/{hold}/release", null)).StatusCode)));
            answers.Order().Should().Equal(200, 409, 409);
            (await Db(db => db.AuditLogs.IgnoreQueryFilters().CountAsync(a => a.Action == "compliance.hold.release" && a.EntityId == hold.ToString()))).Should().Be(1);
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER slow_{tag} ON compliance.legal_holds; DROP FUNCTION compliance.slow_{tag}();");
        }
    }

    [Fact]
    public async Task An_ediscovery_search_counts_past_one_page_of_the_store()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        var one = await DeliverAsync("hoa@bluemail.test", "đếm " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        await stack.SqlAsync($"""
            INSERT INTO mail.messages SELECT r.* FROM mail.messages m, generate_series(1, 5000) g,
                LATERAL jsonb_populate_record(NULL::mail.messages, to_jsonb(m) || jsonb_build_object('id', gen_random_uuid(), 'rfc_message_id', '{tag}-' || g)) r
            WHERE m.id = '{one}'
            """);
        try
        {
            var found = await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/ediscovery/search", new { query = "subject:" + tag }));
            (found.GetProperty("count").GetInt32(), found.GetProperty("countCapped").GetBoolean(), found.GetProperty("items").GetArrayLength()).Should().Be((5001, false, 100));
            (await Db(db => db.AuditLogs.IgnoreQueryFilters().Where(a => a.Action == "compliance.ediscovery.search").Select(a => a.NewValue!).ToListAsync()))
                .Single(v => v.Contains(tag)).Should().Contain("5001", "the audit row says how much was found");
        }
        finally
        {
            await stack.SqlAsync($"DELETE FROM mail.messages WHERE rfc_message_id LIKE '{tag}-%'");
        }
    }

    [Fact]
    public async Task An_ediscovery_export_that_reached_its_limit_says_so()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await DeliverAsync("hoa@bluemail.test", "giới hạn " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        await DeliverAsync("quang@bluemail.test", "giới hạn " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        await using var scope = stack.Api.Services.CreateAsyncScope();
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "hoa@bluemail.test").Select(u => u.TenantId).SingleAsync());
        var node = await scope.ServiceProvider.GetRequiredService<ComplianceScope>().ParseAsync(tenant, "subject:" + tag, default);
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var (all, more) = await ComplianceWorker.HitsAsync(store, tenant, null, node, 2, default);
        (all.Count, more).Should().Be((2, false));
        var (some, cut) = await ComplianceWorker.HitsAsync(store, tenant, null, node, 1, default);
        (some.Count, cut).Should().Be((1, true));

        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            await scope.ServiceProvider.GetRequiredService<ExportBuilder>().EDiscoveryAsync(zip,
                new DataExport { TenantId = tenant, Format = "EML" }, some, cut, () => Task.CompletedTask, default);
        }

        using var read = new ZipArchive(file);
        read.Entries.Select(e => e.FullName).Should().Contain(["INCOMPLETE.txt", "manifest.csv"]);
    }

    [Fact]
    public async Task A_message_whose_content_is_lost_is_named_and_the_rest_is_exported()
    {
        // BUG-520: every export with such a message in it failed, however often it was asked for.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        await DeliverAsync("hoa@bluemail.test", "còn " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        await DeliverAsync("hoa@bluemail.test", "mất " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        var lost = await Db(db => db.Messages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.Subject == "mất " + tag));
        await using (var scope = stack.Api.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlobStore>().DeleteAsync(lost.TenantId, lost.BlobSha256, default);
        }

        try
        {
            foreach (var format in new[] { "MBOX", "EML" })
            {
                var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/ediscovery/export", new { query = "subject:" + tag, format }))).GetGuid();
                var job = await WaitJob(admin, "/api/v1/admin/compliance/exports", id);
                (job.GetProperty("status").GetString(), job.GetProperty("error").GetString()).Should().Be(("DONE", "export_incomplete"), job.ToString());
                using var zip = new ZipArchive(new MemoryStream(await DownloadAsync(admin, id)));
                (await new StreamReader(zip.GetEntry("INCOMPLETE.txt")!.Open()).ReadToEndAsync()).Should().Contain(lost.Id.ToString());
                var manifest = (await new StreamReader(zip.GetEntry("manifest.csv")!.Open()).ReadToEndAsync()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                manifest.Should().HaveCount(3);
                manifest.Single(l => l.Contains(lost.Id.ToString(), StringComparison.Ordinal)).Should().EndWith("\"no\",\"\",\"\"");
            }
        }
        finally
        {
            await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == lost.Id).ExecuteUpdateAsync(m => m.SetProperty(x => x.ExpungedAt, DateTimeOffset.UtcNow)));
        }
    }

    [Fact]
    public async Task EDiscovery_export_has_a_manifest_and_user_export_has_mail_contacts_settings()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        await DeliverAsync("hoa@bluemail.test", "điều tra " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        await DeliverAsync("quang@bluemail.test", "điều tra " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/compliance/ediscovery/export", new { query = "subject:" + tag, format = "MBOX" }))).GetGuid();
        var job = await WaitJob(admin, "/api/v1/admin/compliance/exports", id);
        job.GetProperty("status").GetString().Should().Be("DONE", job.ToString());
        var bytes = await DownloadAsync(admin, id);
        Convert.ToHexStringLower(SHA256.HashData(bytes)).Should().Be(job.GetProperty("sha256").GetString());
        using (var zip = new ZipArchive(new MemoryStream(bytes)))
        {
            zip.Entries.Select(e => e.FullName).Should().Contain(["hoa@bluemail.test.mbox", "quang@bluemail.test.mbox", "manifest.csv"]).And.NotContain("INCOMPLETE.txt");
            var manifest = await new StreamReader(zip.GetEntry("manifest.csv")!.Open()).ReadToEndAsync();
            await using var mbox = zip.GetEntry("hoa@bluemail.test.mbox")!.Open();
            var entries = new List<MboxEntry>();
            await foreach (var e in Mbox.ReadAsync(mbox, 10_000_000))
            {
                entries.Add(e);
            }

            entries.Should().ContainSingle();
            manifest.Should().Contain(Convert.ToHexStringLower(SHA256.HashData(entries[0].Content)), "the manifest hash is of the exported message bytes");
        }

        var adminLink = (await Data(await admin.PostAsync($"/api/v1/exports/{id}/link", null))).GetString()!;
        // BUG-384: the link is used at once; it lasted 2 hours, and the download cannot see roles (they are in BlueID's token), so an
        // administrator who lost the role kept other people's mail within reach that long.
        var signer = stack.Api.Services.GetRequiredService<BlueMail.Infrastructure.Security.SignedUrls>();
        var token = adminLink[(adminLink.LastIndexOf('/') + 1)..];
        signer.Verify(token).Should().NotBeNull();
        signer.Verify(token, DateTimeOffset.UtcNow.Add(ExportLinkHandler.Lifetime).AddSeconds(30)).Should().BeNull("an export link is short-lived");
        ExportLinkHandler.Lifetime.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
        using var other = await Client("minh@bluemail.test");
        (await other.PostAsync($"/api/v1/exports/{id}/link", null)).StatusCode.Should().Be(HttpStatusCode.NotFound, "links are for the requester only");
        // The requester who is no longer a compliance administrator gets no link to other people's mail (BUG-210).
        var lan = await Db(db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.PrimaryEmail == "lan@bluemail.test"));
        using (var demoted = stack.BlueIdClient(stack.BlueId.UserToken(lan.BlueIdSub!, lan.TenantId.ToString(), lan.PrimaryEmail, licenses: ["mail.standard"])))
        {
            (await demoted.GetAsync("/api/v1/admin/compliance/exports")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await Data(await demoted.GetAsync("/api/v1/me/exports"))).EnumerateArray().Should().NotContain(x => x.GetProperty("id").GetGuid() == id);
            (await demoted.PostAsync($"/api/v1/exports/{id}/link", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        // "Download my data".
        await DeliverAsync("minh@bluemail.test", "của tôi " + tag, DateTimeOffset.UtcNow, SystemLabels.Inbox);
        await DeliverAsync("minh@bluemail.test", "lưu trữ " + tag, DateTimeOffset.UtcNow); // archived: in no folder but All Mail (D51)
        var groupId = (await Data(await other.PostAsJsonAsync("/api/v1/contacts/groups", new { name = "Nhóm " + tag }))).GetGuid();
        await Data(await other.PostAsJsonAsync("/api/v1/contacts", new
        {
            displayName = "Bạn " + tag, emails = new[] { new { value = $"ban.{tag}@x.test" } }, phones = Array.Empty<object>(), groupIds = new[] { groupId },
        }));
        var mine = (await Data(await other.PostAsync("/api/v1/me/export", null))).GetGuid();
        (await other.PostAsync("/api/v1/me/export", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var done = await WaitJob(other, "/api/v1/me/exports", mine);
        done.GetProperty("status").GetString().Should().Be("DONE");
        using var userZip = new ZipArchive(new MemoryStream(await DownloadAsync(other, mine)));
        userZip.Entries.Select(e => e.FullName).Should().Contain(["mail/INBOX.mbox", "contacts.vcf", "settings.json"]);
        userZip.Entries.Select(e => e.FullName).Should().NotContain("mail/ALL.mbox", "All Mail is not a folder of its own in exports");
        (await new StreamReader(userZip.GetEntry("mail/Archive.mbox")!.Open()).ReadToEndAsync()).Should().Contain(tag, "archived mail is exported");
        (await new StreamReader(userZip.GetEntry("settings.json")!.Open()).ReadToEndAsync()).Should().Contain("minh@bluemail.test");
        var exported = BlueMail.Application.Features.Contacts.VCard.Read(await new StreamReader(userZip.GetEntry("contacts.vcf")!.Open()).ReadToEndAsync());
        exported.Single(c => c.DisplayName == "Bạn " + tag).Categories.Should().Equal("Nhóm " + tag);
        (await stack.Api.CreateClient().GetAsync("/api/v1/exports/d/forged-token")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
