using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BlueMail.Application.Features.MailAccess;
using BlueMail.Domain.Identity;
using BlueMail.Imap;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.Protocols.Imap;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace BlueMail.IntegrationTests;

/// <summary>Phase 11 / docs/13 3.5: sign-in for IMAP/SMTP with BlueID app passwords, brute force, and revocation of open IMAP connections.</summary>
[Collection(StackCollection.Name)]
public class MailProtocolTests(StackFixture stack)
{
    private MailLoginService Logins() => ActivatorUtilities.CreateInstance<MailLoginService>(stack.Api.Services);

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> f)
    {
        await using var scope = stack.ApiScope();
        return await f(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    private async Task<(Guid User, Guid Tenant)> UserAsync(string email) =>
        await Db(async db => await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == email).Select(u => new ValueTuple<Guid, Guid>(u.Id, u.TenantId)).SingleAsync());

    /// <summary>The person makes an app password in the BlueID portal (docs/13 3.5); returns BlueID's id of it.</summary>
    private async Task<string> AppPasswordAsync(string email, string secret)
    {
        var (user, tenant) = await UserAsync(email);
        return stack.BlueId.AddAppPassword(new FakeBlueId.Person(user.ToString(), tenant.ToString(), email, [], ["mail.standard"]), secret);
    }

    [Fact]
    public async Task While_blueid_cannot_check_passwords_sign_in_fails_for_now_and_counts_no_guess()
    {
        // BUG-115: BlueID restarting made IMAP/SMTP answer "wrong password" (Outlook asks the person for it again) and count a guess.
        var logins = Logins();
        var ip = IPAddress.Parse("198.51.100." + RandomNumberGenerator.GetInt32(1, 250));
        await AppPasswordAsync("quang@bluemail.test", "qqqq wwww eeee rrrr");
        var redis = stack.Api.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        stack.BlueId.AppPasswordsDown = true;
        try
        {
            for (var i = 0; i < MailLoginService.MaxFailuresPerAccount + 2; i++)
            {
                (await logins.AuthenticateAsync("quang@bluemail.test", "qqqqwwwweeeerrrr", false, LoginProtocol.Smtp, ip, default)).Failure
                    .Should().Be(MailLoginFailure.Unavailable);
            }

            (await redis.KeyExistsAsync("bm:authfail:u:quang@bluemail.test")).Should().BeFalse("BlueID being away is not a wrong guess");
        }
        finally
        {
            stack.BlueId.AppPasswordsDown = false;
        }

        (await logins.AuthenticateAsync("quang@bluemail.test", "qqqqwwwweeeerrrr", false, LoginProtocol.Smtp, ip, default)).Failure
            .Should().Be(MailLoginFailure.None, "back at once when BlueID answers again, not locked out");
    }

    [Theory]
    [InlineData(4000, "")]
    [InlineData(4, "\0")]
    public async Task A_name_no_account_can_have_is_refused_and_counted_for_the_network_only(int length, string end)
    {
        // BUG-331: each failure wrote Valkey keys holding the whole name; names of kilobytes filled the shared Valkey.
        // BUG-491: a U+0000 in the name failed in PostgreSQL after BlueID had checked the password and before the guess was counted.
        var logins = Logins();
        var ip = IPAddress.Parse("198.51.100." + RandomNumberGenerator.GetInt32(1, 250));
        var redis = stack.Api.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var network = "bm:authfail:ip:" + BlueMail.Infrastructure.Net.ClientNetwork.Of(ip);
        await redis.KeyDeleteAsync(network);
        var name = new string('a', length) + "@bluemail.test" + end;
        var asked = stack.BlueId.AppPasswordChecks;
        (await logins.AuthenticateAsync(name, "whatever", false, LoginProtocol.Imap, ip, default)).Failure.Should().Be(MailLoginFailure.Wrong);
        stack.BlueId.AppPasswordChecks.Should().Be(asked, "a name no account can have is not sent to BlueID");
        (await redis.KeyExistsAsync("bm:authfail:u:" + name)).Should().BeFalse("no key holds the name");
        ((long)await redis.StringGetAsync(network)).Should().Be(1, "the guess still counts for the network");
        for (var i = 1; i < MailLoginService.MaxFailuresPerIp; i++)
        {
            await logins.AuthenticateAsync(name, "whatever", false, LoginProtocol.Imap, ip, default);
        }

        (await logins.AuthenticateAsync(name, "whatever", false, LoginProtocol.Imap, ip, default)).Failure.Should().Be(MailLoginFailure.Locked);
        await redis.KeyDeleteAsync(network);
    }

    [Fact]
    public async Task Guesses_from_many_addresses_of_one_ipv6_network_count_together()
    {
        // BUG-178: the per-address lock counted full IPv6 addresses; a /64 holder took a new address for every guess.
        var logins = Logins();
        var prefix = $"2001:db8:{RandomNumberGenerator.GetInt32(1, 0xffff):x}:{RandomNumberGenerator.GetInt32(1, 0xffff):x}";
        await AppPasswordAsync("anna@bluemail.test", "abcd efgh ijkl mnop");
        for (var i = 1; i <= MailLoginService.MaxFailuresPerIp; i++)
        {
            // A different account each time: only the network lock can stop this (password spraying).
            await logins.AuthenticateAsync($"ai-{i}@bluemail.test", "wrong", false, LoginProtocol.Imap, IPAddress.Parse($"{prefix}::{i:x}"), default);
        }

        try
        {
            (await logins.AuthenticateAsync("anna@bluemail.test", "abcdefghijklmnop", false, LoginProtocol.Imap, IPAddress.Parse($"{prefix}:1:2:3:4"), default))
                .Failure.Should().Be(MailLoginFailure.Locked);
        }
        finally
        {
            await stack.Api.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase().KeyDeleteAsync($"bm:authfail:ip:{prefix}::");
        }
    }

    [Fact]
    public async Task Guesses_from_elsewhere_do_not_lock_a_person_out_of_their_usual_network()
    {
        // BUG-187: ten wrong passwords from anywhere locked the account everywhere, so anyone could keep someone's mail
        // programs out. The usual network of a person (a sign-in that worked) keeps its own count.
        var logins = Logins();
        await AppPasswordAsync("thao@bluemail.test", "thao thao thao thao");
        var valkey = stack.Api.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        await valkey.KeyDeleteAsync("bm:authfail:u:thao@bluemail.test");
        var home = IPAddress.Parse("192.0.2." + RandomNumberGenerator.GetInt32(1, 250));
        (await logins.AuthenticateAsync("thao@bluemail.test", "thaothaothaothao", false, LoginProtocol.Imap, home, default)).Login.Should().NotBeNull();

        var guess = IPAddress.Parse("203.0.113." + RandomNumberGenerator.GetInt32(1, 250));
        for (var i = 0; i < MailLoginService.MaxFailuresPerAccount; i++)
        {
            await logins.AuthenticateAsync("thao@bluemail.test", "wrong-" + i, false, LoginProtocol.Imap, guess, default);
        }

        try
        {
            (await logins.AuthenticateAsync("thao@bluemail.test", "thaothaothaothao", false, LoginProtocol.Imap, home, default)).Login
                .Should().NotBeNull("her usual network is not locked by someone else's guesses");
            (await logins.AuthenticateAsync("thao@bluemail.test", "thaothaothaothao", false, LoginProtocol.Imap, IPAddress.Parse("198.18.0." + RandomNumberGenerator.GetInt32(1, 250)), default))
                .Failure.Should().Be(MailLoginFailure.Locked, "a network she never used is still held by the account's lock");
        }
        finally
        {
            await valkey.KeyDeleteAsync("bm:authfail:u:thao@bluemail.test");
        }
    }

    [Fact]
    public async Task App_passwords_and_brute_force()
    {
        var logins = Logins();
        var ip = IPAddress.Parse("198.51.100." + RandomNumberGenerator.GetInt32(1, 250));
        await AppPasswordAsync("anna@bluemail.test", "abcd efgh ijkl mnop");
        (await logins.AuthenticateAsync("anna@bluemail.test", "ABCDEFGHIJKLMNOP", false, LoginProtocol.Smtp, ip, default)).Login!.AppPasswordId.Should().NotBeNull(
            "spaces and case of an app password do not matter");
        (await logins.AuthenticateAsync("anna@bluemail.test", StackFixture.UserPassword, false, LoginProtocol.Imap, ip, default)).Failure
            .Should().Be(MailLoginFailure.Wrong, "the account password is BlueID's and never works for mail programs");

        // Ten wrong passwords lock the account for a while, even the right password is not checked then.
        await AppPasswordAsync("thao@bluemail.test", "thao thao thao thao");
        var guess = IPAddress.Parse("203.0.113." + RandomNumberGenerator.GetInt32(1, 250));
        for (var i = 0; i < MailLoginService.MaxFailuresPerAccount; i++)
        {
            await logins.AuthenticateAsync("thao@bluemail.test", "wrong-" + i, false, LoginProtocol.Imap, guess, default);
        }

        var verified = stack.BlueId.Verifications;
        (await logins.AuthenticateAsync("thao@bluemail.test", "thaothaothaothao", false, LoginProtocol.Imap, guess, default)).Failure.Should().Be(MailLoginFailure.Locked);
        stack.BlueId.Verifications.Should().Be(verified, "a locked account is not even asked about");
        await stack.Api.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase().KeyDeleteAsync("bm:authfail:u:thao@bluemail.test");

        // IMAP access turned off by the administrator.
        var (anna, _) = await UserAsync("anna@bluemail.test");
        await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == anna).ExecuteUpdateAsync(m => m.SetProperty(x => x.ImapEnabled, false)));
        (await logins.AuthenticateAsync("anna@bluemail.test", "abcdefghijklmnop", false, LoginProtocol.Imap, ip, default)).Failure.Should().Be(MailLoginFailure.Disabled);
        await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == anna).ExecuteUpdateAsync(m => m.SetProperty(x => x.ImapEnabled, true)));
    }

    [Fact]
    public async Task Open_imap_connections_are_checked_again_even_when_no_change_was_announced()
    {
        // BUG-383: sessions checked their access again only when a Valkey message said so; one missed (Valkey reconnecting, the
        // IMAP process restarting) left a client that keeps talking with full access after IMAP was turned off for it.
        var logins = Logins();
        var registry = new ImapSessionRegistry(logins, stack.Api.Services.GetRequiredService<IConnectionMultiplexer>());
        using var rsa = RSA.Create(2048);
        using var self = new CertificateRequest("CN=imap.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pkcs12), null);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            var session = new ImapSession(tcp.GetStream(), implicitTls: true, IPAddress.Loopback, stack.Api.Services,
                new ImapServerOptions { Hostname = "imap.test" }, () => cert, logins, registry, NullLogger.Instance);
            await session.RunAsync(default);
        });

        await AppPasswordAsync("yen@bluemail.test", "mnop qrst uvwx yzab");
        await using var client = new ImapClient(new ImapClientOptions { CertificateValidation = ImapCertificates.WithPinned([cert]) });
        await client.ConnectAsync("127.0.0.1", port, default);
        await client.LoginAsync("yen@bluemail.test", "mnopqrstuvwxyzab", default);
        var (yen, _) = await UserAsync("yen@bluemail.test");
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == yen)
                .ExecuteUpdateAsync(m => m.SetProperty(x => x.ImapEnabled, false));
        }

        try
        {
            await registry.RecheckAllAsync();
            (await Task.WhenAny(server, Task.Delay(TimeSpan.FromSeconds(10)))).Should().Be(server, "the periodic check closes the session");
        }
        finally
        {
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == yen)
                .ExecuteUpdateAsync(m => m.SetProperty(x => x.ImapEnabled, true));
            listener.Stop();
        }
    }

    [Fact]
    public async Task Revoking_an_app_password_closes_the_open_imap_connection()
    {
        var logins = Logins();
        var registry = new ImapSessionRegistry(logins, stack.Api.Services.GetRequiredService<IConnectionMultiplexer>());
        using var rsa = RSA.Create(2048);
        using var self = new CertificateRequest("CN=imap.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pkcs12), null);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            var session = new ImapSession(tcp.GetStream(), implicitTls: true, IPAddress.Loopback, stack.Api.Services,
                new ImapServerOptions { Hostname = "imap.test" }, () => cert, logins, registry, NullLogger.Instance);
            await session.RunAsync(default);
        });

        var app = await AppPasswordAsync("yen@bluemail.test", "qrst uvwx yzab cdef");
        await using var client = new ImapClient(new ImapClientOptions { CertificateValidation = ImapCertificates.WithPinned([cert]) });
        await client.ConnectAsync("127.0.0.1", port, default);
        await client.LoginAsync("yen@bluemail.test", "qrstuvwxyzabcdef", default);
        var inbox = (await client.ListAsync(default)).Single(f => f.Name == "INBOX");
        (await client.ExamineAsync(inbox, default)).UidValidity.Should().BeGreaterThan(0u);

        // Revoked in the BlueID portal: BlueID tells BlueMail (contract 7.5), which closes the connections that used it.
        var (yen, yenTenant) = await UserAsync("yen@bluemail.test");
        stack.BlueId.RevokeAppPassword(app);
        await stack.PushBlueIdEventAsync(stack.BlueId.Set("user.credentials_changed", "user", yen.ToString(), yenTenant.ToString(),
            new { kind = "app_password_revoked", appPasswordId = app }));

        (await Task.WhenAny(server, Task.Delay(TimeSpan.FromSeconds(10)))).Should().Be(server, "the server side of the session ends at once");
        var act = () => client.CapabilityAsync(default);
        await act.Should().ThrowAsync<Exception>("the connection is closed");
        listener.Stop();
    }

    [Fact]
    public async Task An_implicit_tls_connection_that_never_finishes_the_handshake_ends_quietly()
    {
        // BUG-238: on port 993 the TLS handshake ran before the session's time limits and error handling: a client that sent
        // nothing kept its connection slot for ever, and one that left during the handshake was logged as an unhandled error.
        var logins = Logins();
        var registry = new ImapSessionRegistry(logins, stack.Api.Services.GetRequiredService<IConnectionMultiplexer>());
        using var rsa = RSA.Create(2048);
        using var self = new CertificateRequest("CN=imap.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pkcs12), null);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        async Task Serve()
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            var session = new ImapSession(tcp.GetStream(), implicitTls: true, IPAddress.Loopback, stack.Api.Services,
                new ImapServerOptions { Hostname = "imap.test", AuthTimeout = TimeSpan.FromSeconds(2) }, () => cert, logins, registry, NullLogger.Instance);
            await session.RunAsync(default);
        }

        // Silent: the handshake has the sign-in time limit, then the session ends without an exception.
        var silentServer = Serve();
        using (var silent = new TcpClient())
        {
            await silent.ConnectAsync(IPAddress.Loopback, port);
            (await Task.WhenAny(silentServer, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(silentServer, "the handshake times out");
            await silentServer; // no exception
        }

        // Half a ClientHello, then gone: the client went away, not a server error.
        var leftServer = Serve();
        using (var left = new TcpClient())
        {
            await left.ConnectAsync(IPAddress.Loopback, port);
            await left.GetStream().WriteAsync(new byte[] { 0x16, 0x03, 0x01, 0x02, 0x00, 0x01 });
            left.Close();
        }

        (await Task.WhenAny(leftServer, Task.Delay(TimeSpan.FromSeconds(15)))).Should().Be(leftServer);
        await leftServer; // no exception
        listener.Stop();
    }

    [Fact]
    public async Task The_import_client_signs_in_with_an_oauth_token_and_a_bad_token_is_refused_without_hanging()
    {
        // docs/14 section 9: Microsoft 365 takes only XOAUTH2 for IMAP. BlueMail's own IMAP server speaks the same mechanism
        // (with BlueID tokens), including the RFC 7628 error challenge a bad token gets before the NO.
        var logins = Logins();
        var registry = new ImapSessionRegistry(logins, stack.Api.Services.GetRequiredService<IConnectionMultiplexer>());
        using var rsa = RSA.Create(2048);
        using var self = new CertificateRequest("CN=imap.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pkcs12), null);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                var session = new ImapSession(tcp.GetStream(), implicitTls: true, IPAddress.Loopback, stack.Api.Services,
                    new ImapServerOptions { Hostname = "imap.test" }, () => cert, logins, registry, NullLogger.Instance);
                await session.RunAsync(default);
            }
        });

        var (user, tenant) = await UserAsync("hoa@bluemail.test");
        var token = stack.BlueId.UserToken(user.ToString(), tenant.ToString(), "hoa@bluemail.test", licenses: ["mail.standard"]);
        await using (var client = new ImapClient(new ImapClientOptions { CertificateValidation = ImapCertificates.WithPinned([cert]) }))
        {
            await client.ConnectAsync("127.0.0.1", port, default);
            await client.AuthenticateXOAuth2Async("hoa@bluemail.test", token, default);
            (await client.ListAsync(default)).Should().Contain(f => f.Name == "INBOX");
            await client.LogoutAsync(default);
        }

        await using (var client = new ImapClient(new ImapClientOptions { CertificateValidation = ImapCertificates.WithPinned([cert]), CommandTimeout = TimeSpan.FromSeconds(20) }))
        {
            await client.ConnectAsync("127.0.0.1", port, default);
            var act = () => client.AuthenticateXOAuth2Async("hoa@bluemail.test", "not-a-token", default);
            (await act.Should().ThrowAsync<ImapCommandException>()).Which.IsAuthenticationFailure.Should().BeTrue();
        }

        await stack.Api.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase().KeyDeleteAsync("bm:authfail:u:hoa@bluemail.test");
        (await Task.WhenAny(server, Task.Delay(TimeSpan.FromSeconds(10)))).Should().Be(server);
        listener.Stop();
    }

    [Fact]
    public async Task A_message_whose_content_is_lost_does_not_end_the_fetch_or_the_session()
    {
        // BUG-078: storage lost the content of some messages; Outlook's FETCH of the whole Inbox closed the connection
        // every time, so nothing after the first lost message ever synced.
        var (user, tenant) = await UserAsync("hoa@bluemail.test");
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user).Select(m => m.Id).SingleAsync());
        var token = "lost" + Guid.NewGuid().ToString("N")[..10];
        var shas = new List<byte[]>();
        for (var i = 0; i < 3; i++)
        {
            var raw = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                $"From: x@doitac.test\r\nTo: hoa@bluemail.test\r\nSubject: {token} {i}\r\nMessage-ID: <{Guid.NewGuid()}@t>\r\n\r\nbody {i} {token}\r\n"));
            shas.Add(SHA256.HashData(raw.ToArray()));
            await using var scope = stack.ApiScope();
            var facts = BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(raw), raw);
            raw.Position = 0;
            await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>().DeliverAsync(new BlueMail.MailStore.DeliveryRequest(
                tenant, raw, facts, [new BlueMail.MailStore.MailboxDelivery(mailbox, [BlueMail.Domain.Mail.SystemLabels.Inbox])], DateTimeOffset.UtcNow));
        }

        await stack.Api.Services.GetRequiredService<Amazon.S3.IAmazonS3>().DeleteObjectAsync(
            BlueMail.MailStore.BlobStore.Bucket, BlueMail.MailStore.BlobStore.ObjectKey(tenant, shas[1]));

        var logins = Logins();
        var registry = new ImapSessionRegistry(logins, stack.Api.Services.GetRequiredService<IConnectionMultiplexer>());
        using var rsa = RSA.Create(2048);
        using var self = new CertificateRequest("CN=imap.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pkcs12), null);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            var session = new ImapSession(tcp.GetStream(), implicitTls: true, IPAddress.Loopback, stack.Api.Services,
                new ImapServerOptions { Hostname = "imap.test" }, () => cert, logins, registry, NullLogger.Instance);
            await session.RunAsync(default);
        });

        await using var client = new ImapClient(new ImapClientOptions { CertificateValidation = ImapCertificates.WithPinned([cert]) });
        await client.ConnectAsync("127.0.0.1", port, default);
        await AppPasswordAsync("hoa@bluemail.test", "hoah oahh oahh oahh");
        await client.LoginAsync("hoa@bluemail.test", "hoahoahhoahhoahh", default);
        await client.ExamineAsync((await client.ListAsync(default)).Single(f => f.Name == "INBOX"), default);
        var uids = await client.UidSearchAsync("SUBJECT " + token, default);
        uids.Should().HaveCount(3);

        var got = new List<uint>();
        var fetch = () => client.UidFetchAsync(uids, withBody: true, m =>
        {
            got.Add(m.Uid);
            return Task.CompletedTask;
        }, default);
        (await fetch.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("UNAVAILABLE");
        got.Should().Equal(uids[0], uids[2]);

        await client.CapabilityAsync(default); // the session goes on
        await client.LogoutAsync(default);
        await server;
        listener.Stop();
    }

    [Fact]
    public async Task A_name_without_a_folder_can_be_subscribed_and_a_folder_created_with_it_stays_subscribed() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 3501 6.3.6: SUBSCRIBE does not need the folder to exist.
            var name = "Plan" + Guid.NewGuid().ToString("N")[..6];
            (await Run($"SUBSCRIBE {name}"))[^1].Should().Contain(" OK", "a name without a folder may be subscribed");
            (await Run($"LSUB \"\" {name}")).Should().Contain(l => l.StartsWith("* LSUB (\\Noselect)") && l.Contains($"\"{name}\""));
            (await Run($"LIST (SUBSCRIBED) \"\" {name}")).Should().Contain(l => l.Contains("\\NonExistent") && l.Contains($"\"{name}\""));
            (await Run($"CREATE {name}"))[^1].Should().Contain(" OK");
            (await Run($"LIST (SUBSCRIBED) \"\" {name}")).Should().Contain(l => l.Contains("\\Subscribed") && !l.Contains("\\NonExistent") && l.Contains($"\"{name}\""));
            (await Run($"DELETE {name}"))[^1].Should().Contain(" OK");
            (await Run($"UNSUBSCRIBE {name}"))[^1].Should().Contain(" OK");
            (await Run($"LSUB \"\" {name}")).Should().ContainSingle("only the tagged OK: the name is gone");
        });

    [Fact]
    public async Task A_nul_in_an_argument_does_not_end_the_session() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // PostgreSQL cannot store or compare U+0000: the command failed as a server error and the connection was closed (BUG-490).
            var name = "nul-" + Guid.NewGuid().ToString("N")[..8];
            (await Run($"CREATE \"{name}\0\""))[^1].Should().Contain(" OK");
            (await Run($"STATUS \"{name}\" (MESSAGES)"))[^1].Should().Contain(" OK");
            (await Run("SELECT INBOX"))[^1].Should().Contain(" OK");
            (await Run("SEARCH SUBJECT \"a\0b\""))[^1].Should().Contain(" OK");
            (await Run("SEARCH HEADER Message-ID \"a\0b\""))[^1].Should().Contain(" OK");
            (await Run($"DELETE \"{name}\""))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task A_number_that_is_not_one_gets_bad_and_the_session_goes_on() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // BUG-160: long.Parse threw FormatException/OverflowException out of the session (dropped without an answer).
            (await Run("SELECT INBOX"))[^1].Should().Contain(" OK");
            foreach (var command in new[]
                     {
                         "SEARCH LARGER abc", "SEARCH SMALLER 99999999999999999999999", "SEARCH MODSEQ \"/flags/\\\\Seen\" all 1x",
                         "FETCH 1 BODY.PEEK[]<99999999999999999999.1>",
                     })
            {
                (await Run(command))[^1].Should().Contain(" BAD", command);
                (await Run("NOOP"))[^1].Should().Contain(" OK", "the session is still there after " + command);
            }

            // BUG-170: "NOT NOT …" was one nested call per word.
            (await Run("SEARCH " + string.Concat(Enumerable.Repeat("NOT ", 15_000)) + "ALL"))[^1].Should().Contain(" BAD");
            (await Run("NOOP"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Append_refuses_known_malware_and_records_the_scan_of_other_files()
    {
        // BUG-266: APPEND stored files unscanned ("UNSCANNED", downloadable on the web), and in a shared mailbox other people read them.
        // A harmless file stands in for malware: its hash goes into the known-malware list.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var bad = System.Text.Encoding.ASCII.GetBytes("bluemail imap test file " + tag);
        stack.Api.Services.GetRequiredService<BlueMail.Scanner.MalwareHashList>()
            .Add([BlueMail.Scanner.Sha256Value.From(SHA256.HashData(bad))]);
        string Message(string subject, byte[] file) =>
            $"From: a@doitac.test\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid():N}@t>\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n" +
            "--b\r\nContent-Type: text/plain\r\n\r\nsee file\r\n--b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"a.pdf\"\r\n" +
            "Content-Transfer-Encoding: base64\r\n\r\n" + Convert.ToBase64String(file) + "\r\n--b--\r\n";
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            var infected = Message("bad " + tag, bad);
            (await Run($"APPEND INBOX {{{System.Text.Encoding.UTF8.GetByteCount(infected)}+}}\r\n{infected}"))[^1].Should().Contain(" NO [CANNOT]");
            var clean = Message("good " + tag, System.Text.Encoding.ASCII.GetBytes("an ordinary file " + tag));
            (await Run($"APPEND INBOX {{{System.Text.Encoding.UTF8.GetByteCount(clean)}+}}\r\n{clean}"))[^1].Should().Contain(" OK");
        });

        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        (await db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "bad " + tag)).Should().Be(0, "nothing of a refused APPEND is stored");
        var good = await db.Messages.IgnoreQueryFilters().Where(m => m.Subject == "good " + tag).Select(m => m.Id).SingleAsync();
        (await db.Attachments.IgnoreQueryFilters().Where(a => a.MessageId == good).Select(a => a.VirusStatus).ToListAsync())
            .Should().Equal([BlueMail.Domain.Mail.VirusStatus.Clean]);
    }

    [Fact]
    public async Task Appended_mail_from_someone_else_does_not_pass_for_mail_from_inside()
    {
        // BUG-269: APPEND stored no authentication results, so a message "From" a colleague (or the CEO) put into a mailbox by a mail
        // program showed no "external" banner and could change a meeting as its organizer; only the mailbox's own addresses are trusted.
        var tag = Guid.NewGuid().ToString("N")[..8];
        string Message(string from, string subject) => $"From: {from}\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid():N}@t>\r\n\r\nhi\r\n";
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            foreach (var (from, subject) in new[] { ("lan@bluemail.test", "forged " + tag), ("tuan@bluemail.test", "own " + tag) })
            {
                var msg = Message(from, subject);
                (await Run($"APPEND INBOX {{{System.Text.Encoding.UTF8.GetByteCount(msg)}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            }
        });

        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        (await db.Messages.IgnoreQueryFilters().Where(m => m.Subject == "forged " + tag).Select(m => m.AuthResults).SingleAsync()).Should().Be("{}");
        (await db.Messages.IgnoreQueryFilters().Where(m => m.Subject == "own " + tag).Select(m => m.AuthResults).SingleAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_keyword_must_be_an_atom_it_cannot_carry_lines_into_other_responses() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // BUG-181: keywords were taken from strings and literals and written back unquoted in FLAGS and FETCH.
            var box = "Kw" + Guid.NewGuid().ToString("N")[..6];
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            var msg = $"From: a@doitac.test\r\nSubject: kw\r\nMessage-ID: <{Guid.NewGuid()}@t>\r\n\r\nkw\r\n";
            (await Run($"APPEND {box} {{{System.Text.Encoding.UTF8.GetByteCount(msg)}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            const string injected = "x\r\n* 1 EXPUNGE\r\n* OK [ALERT] fake";
            foreach (var command in new[]
                     {
                         $"STORE 1 +FLAGS ({{{injected.Length}+}}\r\n{injected})", "STORE 1 +FLAGS (\"two words\")", "STORE 1 +FLAGS (a]b)",
                         "STORE 1 +FLAGS (\"a(b\")", $"STORE 1 +FLAGS ({new string('k', 300)})",
                     })
            {
                (await Run(command))[^1].Should().Contain(" BAD", command);
            }

            (await Run("STORE 1 +FLAGS ($Label1 Work-2024)"))[^1].Should().Contain(" OK", "atoms are keywords");
            string Many(string prefix) => string.Join(' ', Enumerable.Range(0, 30).Select(i => prefix + i));
            (await Run($"STORE 1 +FLAGS ({Many("a")})"))[^1].Should().Contain(" OK");
            (await Run($"STORE 1 +FLAGS ({Many("b")})"))[^1].Should().Contain(" NO [LIMIT]", "a message carries at most 50 keywords");
            (await Run($"STORE 1 -FLAGS ({Many("a")})"))[^1].Should().Contain(" OK");
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            var again = await Run($"SELECT {box}");
            again.Should().NotContain(l => l.Contains("EXPUNGE") || l.Contains("ALERT") || l.Contains("two words"));
            again.Should().Contain(l => l.StartsWith("* FLAGS", StringComparison.Ordinal) && l.Contains("$Label1") && l.Contains("Work-2024"));
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task A_saved_search_result_is_used_as_dollar_by_later_commands() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 5182 SEARCHRES.
            var box = "Res" + Guid.NewGuid().ToString("N")[..6];
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            foreach (var subject in new[] { "one x", "two y", "three x" })
            {
                var msg = $"From: a@doitac.test\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid()}@t>\r\n\r\n{subject}\r\n";
                (await Run($"APPEND {box} {{{System.Text.Encoding.UTF8.GetByteCount(msg)}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            }

            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            var uids = (await Run("UID SEARCH ALL")).Single(l => l.StartsWith("* SEARCH", StringComparison.Ordinal)).Split(' ')[2..];
            var saved = await Run("SEARCH RETURN (SAVE) SUBJECT x");
            saved.Should().ContainSingle("RETURN (SAVE) alone gives no untagged result").Which.Should().Contain(" OK");
            (await Run("FETCH $ (FLAGS)")).Where(l => l.StartsWith("* ", StringComparison.Ordinal)).Select(l => l.Split(' ')[1]).Should().Equal("1", "3");
            (await Run("UID SEARCH UID $")).Should().Contain($"* SEARCH {uids[0]} {uids[2]}");
            (await Run("SEARCH RETURN (SAVE MAX) SUBJECT x")).Should().Contain(l => l.StartsWith("* ESEARCH", StringComparison.Ordinal) && l.EndsWith("MAX 3"));
            (await Run("SEARCH $")).Should().Contain("* SEARCH 3", "with MAX only the largest is saved");
            (await Run("STORE $ +FLAGS.SILENT (\\Deleted)"))[^1].Should().Contain(" OK");
            (await Run("EXPUNGE"))[^1].Should().Contain(" OK");
            (await Run("SEARCH $")).Should().Contain("* SEARCH", "the saved message is gone");
            (await Run("SEARCH RETURN (SAVE) NOSUCHKEY"))[^1].Should().Contain(" BAD");
            (await Run("SEARCH $")).Should().Contain("* SEARCH", "a failed search leaves $ empty");
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Sort_return_answers_with_esearch_in_the_sort_order() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 5267 ESORT.
            var box = "Srt" + Guid.NewGuid().ToString("N")[..6];
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            foreach (var subject in new[] { "b", "c", "a" })
            {
                var msg = $"From: a@doitac.test\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid()}@t>\r\n\r\n{subject}\r\n";
                (await Run($"APPEND {box} {{{System.Text.Encoding.UTF8.GetByteCount(msg)}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            }

            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            (await Run("SORT (SUBJECT) UTF-8 ALL")).Should().Contain("* SORT 3 1 2");
            (await Run("SORT RETURN (MIN MAX ALL COUNT) (SUBJECT) UTF-8 ALL"))
                .Should().Contain(l => l.StartsWith("* ESEARCH", StringComparison.Ordinal) && l.EndsWith("MIN 1 MAX 3 ALL 3,1:2 COUNT 3"));
            (await Run("SORT RETURN (BOGUS) (SUBJECT) UTF-8 ALL"))[^1].Should().Contain(" BAD");
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Thread_references_and_orderedsubject_follow_the_stored_headers() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 5256: Message-ID / In-Reply-To / References as the store keeps them.
            var box = "Thr" + Guid.NewGuid().ToString("N")[..6];
            var root = $"{Guid.NewGuid():N}@t";
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            foreach (var (id, extra, subject, date) in new[]
            {
                (root, "", "plan", "Mon, 7 Dec 2026 10:00:00 +0000"),
                ($"{Guid.NewGuid():N}@t", "", "lunch", "Mon, 7 Dec 2026 10:01:00 +0000"),
                ($"{Guid.NewGuid():N}@t", $"In-Reply-To: <{root}>\r\nReferences: <{root}>\r\n", "Re: plan", "Mon, 7 Dec 2026 10:02:00 +0000"),
            })
            {
                var msg = $"From: a@doitac.test\r\nSubject: {subject}\r\nDate: {date}\r\nMessage-ID: <{id}>\r\n{extra}\r\n{subject}\r\n";
                (await Run($"APPEND {box} {{{System.Text.Encoding.UTF8.GetByteCount(msg)}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            }

            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            (await Run("THREAD REFERENCES UTF-8 ALL")).Should().Contain("* THREAD (1 3)(2)");
            (await Run("THREAD ORDEREDSUBJECT UTF-8 ALL")).Should().Contain("* THREAD (1 3)(2)");
            var uids = (await Run("UID SEARCH ALL")).Single(l => l.StartsWith("* SEARCH", StringComparison.Ordinal)).Split(' ')[2..];
            (await Run("UID THREAD REFERENCES UTF-8 SUBJECT plan")).Should().Contain($"* THREAD ({uids[0]} {uids[2]})");
            (await Run("THREAD NOSUCH UTF-8 ALL"))[^1].Should().Contain(" BAD");
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Append_adds_a_message_with_a_known_message_id_except_to_sent() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // BUG-141: APPEND always adds (RFC 3501 6.3.11); only Sent keeps one copy of what SMTP submission already put there.
            var box = "Dup" + Guid.NewGuid().ToString("N")[..6];
            var msg = $"From: tuan@bluemail.test\r\nSubject: twice\r\nMessage-ID: <{Guid.NewGuid():N}@t>\r\n\r\nbody\r\n";
            var literal = $"{{{System.Text.Encoding.UTF8.GetByteCount(msg)}+}}\r\n{msg}";
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            for (var k = 0; k < 2; k++)
            {
                (await Run($"APPEND {box} {literal}"))[^1].Should().Contain(" OK");
                (await Run($"APPEND Sent {literal}"))[^1].Should().Contain(" OK");
            }

            (await Run($"STATUS {box} (MESSAGES)")).Should().Contain(l => l.EndsWith("(MESSAGES 2)", StringComparison.Ordinal));
            (await Run("SELECT Sent"))[^1].Should().Contain(" OK");
            var mid = msg.Split("Message-ID: ")[1].Split("\r\n")[0];
            (await Run($"SEARCH HEADER Message-ID \"{mid}\"")).Single(l => l.StartsWith("* SEARCH", StringComparison.Ordinal))
                .Split(' ').Length.Should().Be(3, "one copy in Sent");
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Theory]
    [InlineData("CLOSE", true)]
    [InlineData("EXPUNGE", true)]
    [InlineData("UID EXPUNGE", true)]
    [InlineData("EXPUNGE", false)]
    public async Task Expunge_leaves_what_another_client_restored_since(string command, bool moved) =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // The session's own list still said \Deleted: the message was deleted for good, out of the Inbox too.
            var id = Guid.NewGuid().ToString("N");
            var msg = $"From: a@doitac.test\r\nSubject: restored\r\nMessage-ID: <{id}@t>\r\n\r\nx\r\n";
            var find = $"UID SEARCH HEADER Message-ID {id}";
            static string Uid(List<string> lines) => lines.Single(l => l.StartsWith("* SEARCH", StringComparison.Ordinal))["* SEARCH".Length..].Trim();
            (await Run($"APPEND Trash {{{msg.Length}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            (await Run("SELECT Trash"))[^1].Should().Contain(" OK");
            var uid = Uid(await Run(find));
            (await Run($"UID STORE {uid} +FLAGS.SILENT (\\Deleted)"))[^1].Should().Contain(" OK");
            await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Other =>
            {
                (await Other("SELECT Trash"))[^1].Should().Contain(" OK");
                (await Other(moved ? $"UID MOVE {uid} INBOX" : $"UID STORE {uid} -FLAGS (\\Deleted)"))[^1].Should().Contain(" OK");
            });

            (await Run(command == "UID EXPUNGE" ? $"UID EXPUNGE {uid}" : command))[^1].Should().Contain(" OK");

            (await Run($"SELECT {(moved ? "INBOX" : "Trash")}"))[^1].Should().Contain(" OK");
            var left = Uid(await Run(find));
            left.Should().NotBeEmpty("it was restored before the expunge");

            // What is marked now does go.
            (await Run($"UID STORE {left} +FLAGS.SILENT (\\Deleted)"))[^1].Should().Contain(" OK");
            (await Run("EXPUNGE")).Should().Contain(l => l.EndsWith(" EXPUNGE", StringComparison.Ordinal));
            Uid(await Run(find)).Should().BeEmpty();
        });

    /// <summary>A new folder with two messages, for two clients that change them.</summary>
    private static async Task<string> TwoMessagesAsync(Func<string, Task<List<string>>> run)
    {
        var box = "Two" + Guid.NewGuid().ToString("N")[..6];
        const string msg = "From: a@doitac.test\r\nSubject: two\r\n\r\nx\r\n";
        (await run($"CREATE {box}"))[^1].Should().Contain(" OK");
        (await run($"APPEND {box} {{{msg.Length}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
        (await run($"APPEND {box} {{{msg.Length}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
        return box;
    }

    [Fact]
    public async Task Store_unchangedsince_spares_what_another_client_changed_meanwhile() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 7162 3.1.3: compared with this session's own old list, so the other client's flags were overwritten.
            var box = await TwoMessagesAsync(Run);
            var modseq = System.Text.RegularExpressions.Regex.Match(string.Join("\n", await Run($"SELECT {box} (CONDSTORE)")), @"HIGHESTMODSEQ (\d+)").Groups[1].Value;
            await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Other =>
            {
                (await Other($"SELECT {box}"))[^1].Should().Contain(" OK");
                (await Other("STORE 1 +FLAGS (\\Flagged)"))[^1].Should().Contain(" OK");
            });

            var answer = await Run($"STORE 1:2 (UNCHANGEDSINCE {modseq}) FLAGS (\\Seen)");
            answer[^1].Should().Contain(" OK [MODIFIED 1] ");
            answer.Should().Contain(l => l.StartsWith("* 1 FETCH ", StringComparison.Ordinal) && l.Contains("\\Flagged", StringComparison.Ordinal) && !l.Contains("\\Seen", StringComparison.Ordinal), "the client learns what it is now");
            answer.Should().Contain(l => l.StartsWith("* 2 FETCH ", StringComparison.Ordinal) && l.Contains("\\Seen", StringComparison.Ordinal));
            (await Run("FETCH 1 (FLAGS)")).Should().Contain(l => l.Contains("\\Flagged", StringComparison.Ordinal) && !l.Contains("\\Seen", StringComparison.Ordinal));
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Storing_the_flags_of_a_message_replaces_a_keyword_another_client_just_added() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 3501 6.4.6: "replace the flags": only the keywords this session knew of were taken away.
            var box = await TwoMessagesAsync(Run);
            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            (await Run("STORE 1:2 +FLAGS (mine keep)"))[^1].Should().Contain(" OK");
            await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Other =>
            {
                (await Other($"SELECT {box}"))[^1].Should().Contain(" OK");
                (await Other("STORE 1 +FLAGS (theirs)"))[^1].Should().Contain(" OK");
            });

            var answer = await Run("STORE 1:2 FLAGS.SILENT (\\Seen keep)");
            answer.Should().NotContain(l => l.Contains(" FETCH ", StringComparison.Ordinal), "it is as this client asked");
            (await Run("FETCH 1:2 (FLAGS)")).Where(l => l.StartsWith("* ", StringComparison.Ordinal)).Should().HaveCount(2)
                .And.OnlyContain(l => l.Contains("\\Seen", StringComparison.Ordinal) && l.Contains("keep", StringComparison.Ordinal)
                                      && !l.Contains("mine", StringComparison.Ordinal) && !l.Contains("theirs", StringComparison.Ordinal));
            (await Run("STORE 1 FLAGS ()"))[^1].Should().Contain(" OK");
            (await Run("FETCH 1 (FLAGS)")).Should().NotContain(l => l.Contains("keep", StringComparison.Ordinal));
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task A_silent_store_still_tells_what_another_client_changed() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 3501 6.4.6: .SILENT holds back only this change; the other client's flag was never told.
            var box = await TwoMessagesAsync(Run);
            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Other =>
            {
                (await Other($"SELECT {box}"))[^1].Should().Contain(" OK");
                (await Other("STORE 1 +FLAGS (\\Flagged)"))[^1].Should().Contain(" OK");
            });

            var answer = await Run("STORE 1:2 +FLAGS.SILENT (\\Seen zeta Alpha)");
            answer.Should().Contain(l => l.StartsWith("* 1 FETCH ", StringComparison.Ordinal) && l.Contains("\\Flagged", StringComparison.Ordinal) && l.Contains("\\Seen", StringComparison.Ordinal));
            answer.Should().NotContain(l => l.StartsWith("* 2 FETCH ", StringComparison.Ordinal), "nobody else changed this one");
            (await Run("STORE 1:2 -FLAGS.SILENT (\\Seen zeta)")).Should().NotContain(l => l.Contains(" FETCH ", StringComparison.Ordinal));
            (await Run("STORE 1:2 FLAGS.SILENT (\\Answered)")).Should().NotContain(l => l.Contains(" FETCH ", StringComparison.Ordinal));
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task A_message_that_arrives_while_a_folder_is_selected_is_told_by_the_next_command() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // The list was read before the folder's HIGHESTMODSEQ: what came between them stayed unknown until something else changed.
            var box = await TwoMessagesAsync(Run);
            await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Other =>
            {
                const string msg = "From: a@doitac.test\r\nSubject: between\r\n\r\nx\r\n";
                var came = 0;
                using var listener = new System.Diagnostics.ActivityListener
                {
                    ShouldListenTo = s => s.Name == "Npgsql",
                    Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllData,
                    ActivityStopped = a =>
                    {
                        // Right after SELECT read the folder's messages (the statement that lists every one of them).
                        if (a.TagObjects.Any(t => t.Value is string sql && sql.Contains("ORDER BY ml.imap_uid", StringComparison.Ordinal)) && Interlocked.Exchange(ref came, 1) == 0)
                        {
                            Task.Run(() => Other($"APPEND {box} {{{msg.Length}+}}\r\n{msg}")).GetAwaiter().GetResult()[^1].Should().Contain(" OK");
                        }
                    },
                };
                System.Diagnostics.ActivitySource.AddActivityListener(listener);
                var select = await Run($"SELECT {box}");
                came.Should().Be(1, "the message came while the folder was read");
                (select.Contains("* 3 EXISTS") || (await Run("NOOP")).Contains("* 3 EXISTS")).Should().BeTrue("the client hears of the third message");
            });
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task A_qresync_client_that_loses_its_connection_while_an_expunge_is_held_back_still_learns_of_it() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 7162 3.2: the answer to FETCH by number may not contain the expunge, but it told a newer MODSEQ (another message's flag).
            // The client kept that as the highest one, and the removed message stayed in it for ever.
            var box = await TwoMessagesAsync(Run);
            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            long known = 0;
            string validity = "";
            await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Other =>
            {
                static long Code(List<string> lines) => long.Parse(System.Text.RegularExpressions.Regex.Matches(string.Join('\n', lines), @"\[HIGHESTMODSEQ (\d+)\]")[^1].Groups[1].Value,
                    System.Globalization.CultureInfo.InvariantCulture);
                (await Other("ENABLE QRESYNC"))[^1].Should().Contain(" OK");
                var selected = await Other($"SELECT {box}");
                known = Code(selected);
                validity = System.Text.RegularExpressions.Regex.Match(string.Join('\n', selected), @"UIDVALIDITY (\d+)").Groups[1].Value;
                (await Run("UID STORE 1 +FLAGS (\\Deleted)"))[^1].Should().Contain(" OK");
                (await Run("EXPUNGE"))[^1].Should().Contain(" OK").And.NotContain("HIGHESTMODSEQ", "this client did not ask for QRESYNC");
                (await Run("UID STORE 2 +FLAGS (\\Flagged)"))[^1].Should().Contain(" OK");

                var answer = await Other("FETCH 1 (FLAGS)");
                answer.Should().NotContain(l => l.Contains("VANISHED", StringComparison.Ordinal)).And.Contain(l => l.StartsWith("* 2 FETCH (UID 2 ", StringComparison.Ordinal));
                Code(answer).Should().Be(known, "newer mod-sequences were told, but not the expunge");
            });

            await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Back =>
            {
                await Back("ENABLE QRESYNC");
                (await Back($"SELECT {box} (QRESYNC ({validity} {known}))")).Should().Contain("* VANISHED (EARLIER) 1");
            });
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task With_qresync_answers_to_store_and_expunge_carry_uid_and_modseq() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 7162 3.2.4, 3.2.7: a QRESYNC client files changes under the UID; STORE by number answered without it.
            var box = await TwoMessagesAsync(Run);
            (await Run("ENABLE QRESYNC"))[^1].Should().Contain(" OK");
            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            (await Run("STORE 1 +FLAGS (\\Flagged)"))[0].Should().MatchRegex(@"^\* 1 FETCH \(UID 1 FLAGS \(.*\\Flagged.*\) MODSEQ \(\d+\)\)$");
            (await Run("STORE 1 +FLAGS.SILENT (\\Answered)"))[0].Should().MatchRegex(@"^\* 1 FETCH \(UID 1 MODSEQ \(\d+\)\)$");
            (await Run("FETCH 2 (BODY[TEXT])"))[0].Should().StartWith("* 2 FETCH (UID 2 ", "reading it set \\Seen");
            (await Run("STORE 1 +FLAGS.SILENT (\\Deleted)"))[^1].Should().Contain(" OK");
            var gone = await Run("EXPUNGE");
            gone.Should().Contain("* VANISHED 1");
            gone[^1].Should().MatchRegex(@"OK \[HIGHESTMODSEQ \d+\] ");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task All_mail_holds_every_message_outside_trash_and_spam() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 6154 \All (docs/00 D51).
            (await Run("LIST \"\" \"All Mail\" RETURN (SPECIAL-USE)")).Should().Contain(l => l.Contains("\\All", StringComparison.Ordinal));
            var id = Guid.NewGuid().ToString("N");
            var msg = $"From: a@doitac.test\r\nSubject: all {id}\r\nMessage-ID: <{id}@t>\r\n\r\nx\r\n";
            (await Run($"APPEND INBOX {{{msg.Length}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            var find = $"UID SEARCH HEADER Message-ID {id}";
            (await Run("SELECT \"All Mail\""))[^1].Should().Contain(" OK");
            var uid = (await Run(find)).Single(l => l.StartsWith("* SEARCH ", StringComparison.Ordinal))["* SEARCH ".Length..];

            // Archived (out of INBOX into a label): still there, same UID.
            var box = "AllM" + id[..6];
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            (await Run("SELECT INBOX"))[^1].Should().Contain(" OK");
            (await Run($"UID MOVE {(await Run(find)).Single(l => l.StartsWith("* SEARCH ", StringComparison.Ordinal))["* SEARCH ".Length..]} {box}"))[^1].Should().Contain(" OK");
            (await Run("SELECT \"All Mail\""))[^1].Should().Contain(" OK");
            (await Run(find)).Should().Contain($"* SEARCH {uid}");

            // Deleted in All Mail: goes to Trash and leaves All Mail.
            (await Run($"UID STORE {uid} +FLAGS.SILENT (\\Deleted)"))[^1].Should().Contain(" OK");
            (await Run("EXPUNGE")).Should().Contain(l => l.EndsWith(" EXPUNGE", StringComparison.Ordinal));
            (await Run(find)).Should().Contain("* SEARCH");
            (await Run("SELECT Trash"))[^1].Should().Contain(" OK");
            var inTrash = (await Run(find)).Single(l => l.StartsWith("* SEARCH ", StringComparison.Ordinal))["* SEARCH ".Length..];

            // Back out of Trash: in All Mail again, with a new UID.
            (await Run($"UID MOVE {inTrash} INBOX"))[^1].Should().Contain(" OK");
            (await Run("SELECT \"All Mail\""))[^1].Should().Contain(" OK");
            var again = (await Run(find)).Single(l => l.StartsWith("* SEARCH ", StringComparison.Ordinal))["* SEARCH ".Length..];
            long.Parse(again, System.Globalization.CultureInfo.InvariantCulture).Should().BeGreaterThan(long.Parse(uid, System.Globalization.CultureInfo.InvariantCulture));
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Multiappend_adds_several_messages_in_one_command_or_none() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 3502.
            var box = "Multi" + Guid.NewGuid().ToString("N")[..6];
            string Literal(string subject)
            {
                var msg = $"From: a@doitac.test\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid():N}@t>\r\n\r\n{subject}\r\n";
                return $"{{{System.Text.Encoding.UTF8.GetByteCount(msg)}+}}\r\n{msg}";
            }

            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            var three = await Run($"APPEND {box} (\\Seen) {Literal("one")} {Literal("two")} \"07-Dec-2026 10:00:00 +0000\" {Literal("three")}");
            three[^1].Should().MatchRegex(@" OK \[APPENDUID \d+ \d+,\d+,\d+\]");
            (await Run($"STATUS {box} (MESSAGES UNSEEN)")).Should().Contain(l => l.EndsWith("(MESSAGES 3 UNSEEN 2)", StringComparison.Ordinal));
            (await Run($"APPEND {box} {Literal("four")} (\\Seen) \"not a date\" {Literal("five")}"))[^1].Should().Contain(" BAD");
            (await Run($"STATUS {box} (MESSAGES)")).Should().Contain(l => l.EndsWith("(MESSAGES 3)", StringComparison.Ordinal), "a bad message adds none");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Fetch_binary_decodes_parts_and_sends_nul_as_literal8() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 3516.
            var box = "Bin" + Guid.NewGuid().ToString("N")[..6];
            var msg = "From: a@doitac.test\r\nSubject: bin\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\n"
                + "Content-Type: text/plain\r\n\r\nhi\r\n--b\r\nContent-Type: application/octet-stream\r\nContent-Transfer-Encoding: base64\r\n\r\n"
                + "AGFiYwBkZWY=\r\n--b--\r\n";
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            (await Run($"APPEND {box} {{{msg.Length}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            var fetch = await Run("FETCH 1 (BINARY.SIZE[2] BINARY.PEEK[2] BINARY.PEEK[1])");
            fetch[0].Should().StartWith("* 1 FETCH (BINARY.SIZE[2] 8 BINARY[2] ~{8}");
            string.Join("\n", fetch).Should().Contain("BINARY[1] {2}");
            (await Run("FETCH 1 (FLAGS)")).Should().Contain(l => l.StartsWith("* 1 FETCH (FLAGS", StringComparison.Ordinal) && !l.Contains("\\Seen", StringComparison.Ordinal),
                "PEEK leaves the message unread");
            (await Run("FETCH 1 (BINARY[1.HEADER])"))[^1].Should().Contain(" BAD");
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task One_account_holds_only_a_bounded_number_of_signed_in_connections()
    {
        // BUG-313: the only limits were per process and per address: one account from many addresses took every connection.
        const string email = "tuan@bluemail.test", password = "tuan tuan tuan tuan";
        var logins = Logins();
        var registry = new ImapSessionRegistry(logins, stack.Api.Services.GetRequiredService<IConnectionMultiplexer>());
        using var rsa = RSA.Create(2048);
        using var self = new CertificateRequest("CN=imap.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pkcs12), null);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource();
        var sessions = new List<Task>();
        var accept = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient accepted;
                try
                {
                    accepted = await listener.AcceptTcpClientAsync(stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                lock (sessions)
                {
                    sessions.Add(Task.Run(async () =>
                    {
                        using (accepted)
                        {
                            var session = new ImapSession(accepted.GetStream(), implicitTls: true, IPAddress.Loopback, stack.Api.Services,
                                new ImapServerOptions { Hostname = "imap.test", MaxConnectionsPerUser = 2 }, () => cert, logins, registry, NullLogger.Instance);
                            await session.RunAsync(default);
                        }
                    }));
                }
            }
        });

        await AppPasswordAsync(email, password);
        async Task<(TcpClient Tcp, System.Net.Security.SslStream Tls, StreamReader Reader, string Login)> Connect()
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var tls = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, c, _, _) => c is not null && c.GetCertHashString() == cert.GetCertHashString());
            await tls.AuthenticateAsClientAsync("imap.test");
            var reader = new StreamReader(tls, System.Text.Encoding.UTF8);
            await reader.ReadLineAsync(); // greeting
            await tls.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"a LOGIN {email} {password.Replace(" ", "", StringComparison.Ordinal)}\r\n"));
            await tls.FlushAsync();
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null && !line.StartsWith("a ", StringComparison.Ordinal))
            {
            }

            return (tcp, tls, reader, line ?? "");
        }

        var open = new List<(TcpClient Tcp, System.Net.Security.SslStream Tls, StreamReader Reader, string Login)>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                open.Add(await Connect());
            }

            open.Select(c => c.Login).Should().SatisfyRespectively(
                a => a.Should().StartWith("a OK"), b => b.Should().StartWith("a OK"), c => c.Should().StartWith("a NO [LIMIT]"));

            // One mail program closes a connection: the account may sign in again.
            open[0].Tcp.Dispose();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var user = (await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == email))).Id;
            while (registry.CountOf(user) > 1 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            var again = await Connect();
            open.Add(again);
            again.Login.Should().StartWith("a OK");
        }
        finally
        {
            foreach (var c in open)
            {
                c.Reader.Dispose();
                await c.Tls.DisposeAsync();
                c.Tcp.Dispose();
            }

            await stop.CancelAsync();
            listener.Stop();
            await accept;
            Task[] all;
            lock (sessions)
            {
                all = [.. sessions];
            }

            await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task Imap_searches_wait_for_one_of_the_persons_search_places() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // BUG-317: every session's text search read the whole folder at once; they share the person's two search places.
            var tuan = (await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "tuan@bluemail.test"))).Id;
            (await Run("SELECT INBOX"))[^1].Should().Contain(" OK");
            var a = await BlueMail.MailStore.Search.SearchGate.EnterAsync(tuan, default);
            var b = await BlueMail.MailStore.Search.SearchGate.EnterAsync(tuan, default);
            Task<List<string>> search;
            try
            {
                search = Run("SEARCH TEXT nothing-like-this");
                await Task.Delay(1000);
                search.IsCompleted.Should().BeFalse("both of the person's search places are taken");
            }
            finally
            {
                a.Dispose();
                b.Dispose();
            }

            (await search.WaitAsync(TimeSpan.FromSeconds(30)))[^1].Should().Contain(" OK");
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task A_select_takes_its_share_of_the_selected_rows_and_gives_it_back() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // BUG-308: every selected folder holds all its messages in memory; one person selecting a large folder in many sessions
            // filled the container. A SELECT past the person's part of the budget is refused with [LIMIT], and gives it back.
            Guid tuan;
            await using (var scope = stack.ApiScope())
            {
                tuan = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters()
                    .Where(u => u.PrimaryEmail == "tuan@bluemail.test").Select(u => u.Id).SingleAsync();
            }

            var budget = SelectedRows.Default;
            var box = "Rows" + Guid.NewGuid().ToString("N")[..6];
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            const string msg = "From: a@doitac.test\r\nSubject: rows\r\n\r\nx\r\n";
            (await Run($"APPEND {box} {{{msg.Length}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            using (var held = budget.TryTake(tuan, budget.MaxRowsPerUser))
            {
                held.Should().NotBeNull();
                (await Run($"SELECT {box}"))[^1].Should().Contain(" NO [LIMIT]", "the person's part is held");
            }

            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            budget.TryTake(tuan, budget.MaxRowsPerUser).Should().BeNull("the selected folder holds its share");
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            using (var again = budget.TryTake(tuan, budget.MaxRowsPerUser))
            {
                again.Should().NotBeNull("UNSELECT gave the share back");
            }

            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Search_and_fetch_of_large_messages_wait_for_the_memory_budget() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // BUG-277: a text search kept every message it read in memory until its end, and fetches of large messages were outside
            // the budget: a search of a 5000-message folder or twenty sessions fetching large mail ran the container out of memory.
            var box = "Mem" + Guid.NewGuid().ToString("N")[..6];
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            var big = "From: a@doitac.test\r\nSubject: big\r\n\r\n" + string.Concat(Enumerable.Repeat(new string('x', 998) + "\r\n", 1100)) + "needle\r\n";
            (await Run($"APPEND {box} {{{System.Text.Encoding.UTF8.GetByteCount(big)}+}}\r\n{big}"))[^1].Should().Contain(" OK");
            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            foreach (var command in new[] { "SEARCH TEXT needle", "FETCH 1 BODY.PEEK[]" })
            {
                var held = await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(long.MaxValue, default);
                Task<List<string>> answer;
                try
                {
                    answer = Run(command);
                    await Task.Delay(1500);
                    answer.IsCompleted.Should().BeFalse(command + " waits while the budget is held");
                }
                finally
                {
                    held.Dispose();
                }

                (await answer.WaitAsync(TimeSpan.FromSeconds(60)))[^1].Should().Contain(" OK");
            }

            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Catenate_cannot_put_together_more_than_one_message_may_hold() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // BUG-271: URLs were not counted, and the whole command was put together in memory: 55 URLs of a 1 MB message made
            // 55 MB (past the 50 MB a message may have), and more URLs ran the IMAP container out of memory.
            var box = "Big" + Guid.NewGuid().ToString("N")[..6];
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            var line = new string('x', 998) + "\r\n";
            var big = "From: a@doitac.test\r\nSubject: big\r\n\r\n" + string.Concat(Enumerable.Repeat(line, 1050));
            (await Run($"APPEND {box} {{{System.Text.Encoding.UTF8.GetByteCount(big)}+}}\r\n{big}"))[^1].Should().Contain(" OK");
            var urls = string.Join(" ", Enumerable.Repeat($"URL \"/{box}/;UID=1\"", 55));
            (await Run($"APPEND {box} CATENATE ({urls})"))[^1].Should().Contain(" NO [TOOBIG]");
            (await Run($"STATUS {box} (MESSAGES)")).Should().Contain(l => l.EndsWith("(MESSAGES 1)", StringComparison.Ordinal));
            (await Run($"APPEND {box} CATENATE ({string.Join(" ", Enumerable.Repeat($"URL \"/{box}/;UID=1\"", 3))})"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task The_label_change_log_is_pruned_and_qresync_still_names_what_vanished() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // BUG-324: mail.label_changes kept every row forever and IMAP read a folder's whole history into memory.
            var box = "Prune" + Guid.NewGuid().ToString("N")[..6];
            string Lit(string text) => $"{{{System.Text.Encoding.UTF8.GetByteCount(text)}+}}\r\n{text}";
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            for (var i = 1; i <= 3; i++)
            {
                (await Run($"APPEND {box} {Lit($"From: a@doitac.test\r\nSubject: prune {i}\r\n\r\nbody {i}\r\n")}"))[^1].Should().Contain(" OK");
            }

            (await Run("ENABLE QRESYNC"))[^1].Should().Contain(" OK");
            var first = await Run($"SELECT {box}");
            var validity = System.Text.RegularExpressions.Regex.Match(string.Join("\n", first), @"UIDVALIDITY (\d+)").Groups[1].Value;
            var modseq = System.Text.RegularExpressions.Regex.Match(string.Join("\n", first), @"HIGHESTMODSEQ (\d+)").Groups[1].Value;
            (await Run("UID STORE 2 +FLAGS (\\Deleted)"))[^1].Should().Contain(" OK");
            (await Run("EXPUNGE"))[^1].Should().Contain(" OK");
            (await Run("UID STORE 1 +FLAGS (\\Seen)"))[^1].Should().Contain(" OK");
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");

            async Task Vanished(string why)
            {
                var again = await Run($"SELECT {box} (QRESYNC ({validity} {modseq}))");
                again.Should().Contain("* VANISHED (EARLIER) 2", why);
                (await Run("UNSELECT"))[^1].Should().Contain(" OK");
                (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
                var fetched = await Run($"UID FETCH 1:* (FLAGS) (CHANGEDSINCE {modseq} VANISHED)");
                fetched.Should().Contain("* VANISHED (EARLIER) 2", why);
                fetched.Should().Contain(l => l.Contains("UID 1 ") && l.Contains("\\Seen"), why);
                (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            }

            await Vanished("the history names the expunged UID");
            var label = await Db(db => db.Labels.IgnoreQueryFilters().Where(l => l.Name == box).Select(l => l.Id).SingleAsync());
            await using (var scope = stack.ApiScope())
            {
                await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>().PruneLabelChangesAsync(TimeSpan.Zero, TimeSpan.Zero, 0, 100_000);
            }

            var left = await Db(db => db.LabelChanges.IgnoreQueryFilters().Where(c => c.LabelId == label).Select(c => c.Change).ToListAsync());
            left.Should().Equal([BlueMail.Domain.Mail.LabelChangeKind.Pruned], "FLAGS, ADDED and REMOVED rows past their use are gone; one mark stays");
            await Vanished("past the pruned history every UID not in the folder is named");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Catenate_builds_a_message_from_text_and_parts_of_messages_already_here() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 4469 with RFC 5092 URLs.
            var box = "Cat" + Guid.NewGuid().ToString("N")[..6];
            string Lit(string text) => $"{{{System.Text.Encoding.UTF8.GetByteCount(text)}+}}\r\n{text}";
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            (await Run($"APPEND {box} {Lit("From: a@doitac.test\r\nSubject: first\r\n\r\nHello body\r\n")}"))[^1].Should().Contain(" OK");
            var validity = System.Text.RegularExpressions.Regex.Match((await Run($"STATUS {box} (UIDVALIDITY)"))[0], @"UIDVALIDITY (\d+)").Groups[1].Value;
            var made = await Run($"APPEND {box} CATENATE (URL \"/{box};UIDVALIDITY={validity}/;UID=1/;SECTION=HEADER\" TEXT {Lit("new body\r\n")}) "
                + $"CATENATE (TEXT {Lit("X: y\r\n\r\n")} URL \"/{box}/;UID=1/;SECTION=TEXT/;PARTIAL=0.5\")");
            made[^1].Should().MatchRegex(@" OK \[APPENDUID \d+ 2,3\]");
            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            var fetched = string.Join("\n", await Run("FETCH 2:3 BODY.PEEK[]"));
            fetched.Should().Contain("From: a@doitac.test\nSubject: first\n\nnew body").And.Contain("X: y\n\nHello)");
            var bad = await Run($"APPEND {box} CATENATE (TEXT {Lit("X: 1\r\n\r\n")} URL \"/{box};UIDVALIDITY=1{validity}/;UID=1\")");
            bad[^1].Should().Contain(" NO [BADURL");
            (await Run($"APPEND {box}nope CATENATE (URL \"/{box}/;UID=1\")"))[^1].Should().Contain("NO [TRYCREATE]");
            (await Run($"STATUS {box} (MESSAGES)")).Should().Contain(l => l.EndsWith("(MESSAGES 3)", StringComparison.Ordinal));
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Search_contexts_give_partial_results_and_stay_up_to_date() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 5267 4 (CONTEXT=SEARCH/SORT) and RFC 9394 (PARTIAL).
            var box = "Ctx" + Guid.NewGuid().ToString("N")[..6];
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            for (var n = 1; n <= 5; n++)
            {
                var msg = $"From: a@doitac.test\r\nSubject: s{n}\r\n\r\nbody {n}\r\n";
                (await Run($"APPEND {box} {{{msg.Length}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            }

            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            (await Run("SEARCH RETURN (PARTIAL 4:2) ALL"))[0].Should().EndWith(" PARTIAL (2:4 2:4)");
            (await Run("SEARCH RETURN (PARTIAL -1:-2) ALL"))[0].Should().EndWith(" PARTIAL (-1:-2 4:5)");
            (await Run("SORT RETURN (PARTIAL 1:2) (REVERSE ARRIVAL) US-ASCII ALL"))[0].Should().EndWith(" PARTIAL (1:2 5,4)");
            (await Run("SEARCH RETURN (PARTIAL 1:*) ALL"))[^1].Should().Contain(" BAD");

            (await Run("STORE 1,2 +FLAGS.SILENT (\\Seen)"))[^1].Should().Contain(" OK");
            var live = await Run("SEARCH RETURN (UPDATE ALL) SEEN");
            live[0].Should().EndWith(" ALL 1:2");
            var tag = live[^1].Split(' ')[0];
            (await Run("STORE 4:5 +FLAGS.SILENT (\\Seen)")).Should().Contain($"* ESEARCH (TAG \"{tag}\") ADDTO (3 4:5)");
            (await Run("STORE 1 -FLAGS.SILENT (\\Seen)")).Should().Contain($"* ESEARCH (TAG \"{tag}\") REMOVEFROM (1 1)");
            (await Run("STORE 4 +FLAGS.SILENT (\\Deleted)"))[^1].Should().Contain(" OK");
            var expunge = await Run("EXPUNGE");
            var removed = expunge.FindIndex(l => l == $"* ESEARCH (TAG \"{tag}\") REMOVEFROM (2 4)");
            removed.Should().BeGreaterThan(-1).And.BeLessThan(expunge.IndexOf("* 4 EXPUNGE"), "numbered as the client knew them, before EXPUNGE");
            (await Run($"CANCELUPDATE \"{tag}\""))[^1].Should().Contain(" OK");
            (await Run("STORE 3 +FLAGS.SILENT (\\Seen)")).Should().NotContain(l => l.Contains("ESEARCH", StringComparison.Ordinal));
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Uidbatches_splits_the_folder_newest_first() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            var box = "Bat" + Guid.NewGuid().ToString("N")[..6];
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            (await Run($"SELECT {box}"))[^1].Should().Contain(" OK");
            (await Run("UIDBATCHES 1000"))[0].Should().Be($"* UIDBATCHES (TAG \"t4\")");
            for (var n = 1; n <= 3; n++)
            {
                var msg = $"From: a@doitac.test\r\nSubject: b{n}\r\n\r\nx\r\n";
                (await Run($"APPEND {box} {{{msg.Length}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            }

            (await Run("NOOP"))[^1].Should().Contain(" OK");
            (await Run("UIDBATCHES 1000"))[0].Should().MatchRegex(@"^\* UIDBATCHES \(TAG ""t\d+""\) (\d+):(\d+)$", "one batch, highest UID first");
            (await Run("UIDBATCHES 1000 2:3"))[0].Should().MatchRegex(@"^\* UIDBATCHES \(TAG ""t\d+""\)$", "there is only one batch");
            (await Run("UIDBATCHES 100"))[^1].Should().Contain("NO [TOOFEW]");
            (await Run("UIDBATCHES 100 1:1"))[^1].Should().Contain("NO [TOOFEW]");
            (await Run("UIDBATCHES 1000 4:1"))[^1].Should().Contain(" BAD [CLIENTBUG]");
            (await Run("UIDBATCHES 1000 1:101"))[^1].Should().Contain("NO [TOOMANY]");
            (await Run("UNSELECT"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Notify_tells_about_other_folders_without_being_asked() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async (Run, Unsolicited) =>
        {
            // RFC 5465.
            var box = "Ntf" + Guid.NewGuid().ToString("N")[..6];
            var msg = "From: a@doitac.test\r\nSubject: n\r\n\r\nx\r\n";
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            (await Run($"APPEND {box} {{{msg.Length}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
            var set = await Run($"NOTIFY SET STATUS (MAILBOXES {box} (MessageNew MessageExpunge FlagChange)) (PERSONAL (MailboxName))");
            set[^1].Should().Contain(" OK");
            set.Should().Contain(l => l.StartsWith("* STATUS ", StringComparison.Ordinal) && l.Contains("MESSAGES 1 ", StringComparison.Ordinal)
                && l.Contains("HIGHESTMODSEQ", StringComparison.Ordinal));
            (await Run("NOTIFY SET (PERSONAL (AnnotationChange))"))[^1].Should().Contain("NO [BADEVENT");
            (await Run($"NOTIFY SET (MAILBOXES {box} (MessageNew FlagChange))"))[^1].Should().Contain(" BAD");
            (await Run($"NOTIFY SET (MAILBOXES {box} (MessageNew MessageExpunge FlagChange)) (PERSONAL (MailboxName))"))[^1].Should().Contain(" OK");

            // Another connection adds a message and a folder; this one hears of both without sending a command.
            await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Other =>
            {
                (await Other($"APPEND {box} {{{msg.Length}+}}\r\n{msg}"))[^1].Should().Contain(" OK");
                (await Other($"CREATE {box}x"))[^1].Should().Contain(" OK");
            });
            var heard = new List<string>();
            while (!(heard.Any(l => l.Contains("MESSAGES 2 ", StringComparison.Ordinal)) && heard.Any(l => l.StartsWith("* LIST () ", StringComparison.Ordinal))))
            {
                heard.Add((await Unsolicited(TimeSpan.FromSeconds(15)))!);
            }

            (await Run("NOTIFY NONE"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}x"))[^1].Should().Contain(" OK");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    [Fact]
    public async Task Urlauth_lets_the_owner_sign_urls_that_others_fetch_until_resetkey() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // RFC 4467.
            var box = "Url" + Guid.NewGuid().ToString("N")[..6];
            var msg = "From: a@doitac.test\r\nSubject: url\r\n\r\nsecret body\r\n";
            (await Run($"CREATE {box}"))[^1].Should().Contain(" OK");
            var uid = System.Text.RegularExpressions.Regex.Match((await Run($"APPEND {box} {{{msg.Length}+}}\r\n{msg}"))[^1], @"APPENDUID \d+ (\d+)").Groups[1].Value;
            var url = $"imap://tuan@bluemail.test@imap.test/{box}/;uid={uid}/;section=text";
            string Signed(List<string> lines) => lines[0].Split(' ', 3)[2].Trim('"');

            var mine = Signed(await Run($"GENURLAUTH \"{url};urlauth=user+tuan@bluemail.test\" INTERNAL"));
            mine.Should().MatchRegex(@";urlauth=user\+tuan@bluemail\.test:internal:[0-9a-f]{64}$");
            var anyone = Signed(await Run($"GENURLAUTH \"{url};urlauth=authuser\" INTERNAL"));
            (await Run($"GENURLAUTH \"{url};urlauth=anonymous\" INTERNAL"))[^1].Should().Contain("NO [BADURL");
            (await Run($"GENURLAUTH \"imap://quang@bluemail.test@imap.test/INBOX/;uid=1;urlauth=authuser\" INTERNAL"))[^1].Should().Contain("NO [BADURL",
                "only the owner signs");

            // URLFETCH and GENURLAUTH read the whole message: they wait while the budget for large messages is held (BUG-297).
            foreach (var command in new[] { $"URLFETCH \"{mine}\"", $"GENURLAUTH \"{url};urlauth=authuser\" INTERNAL" })
            {
                var held = await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(long.MaxValue, default);
                Task<List<string>> answer;
                try
                {
                    answer = Run(command);
                    await Task.Delay(1500);
                    answer.IsCompleted.Should().BeFalse(command + " waits while the budget is held");
                }
                finally
                {
                    held.Dispose();
                }

                (await answer.WaitAsync(TimeSpan.FromSeconds(60)))[^1].Should().Contain(" OK");
            }

            var fetched = await Run($"URLFETCH \"{mine}\" \"{mine[..^4]}0000\"");
            fetched.Should().Contain("secret body").And.Contain(l => l.EndsWith(" NIL", StringComparison.Ordinal), "a forged token gets nothing");

            // URLAUTH=BINARY (RFC 5524): a part, its structure and its decoded content.
            var b64 = "From: a@doitac.test\r\nSubject: bin\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nContent-Type: text/x-mine\r\n"
                      + "Content-Transfer-Encoding: base64\r\n\r\naGVsbG8gd29ybGQ=\r\n--b--\r\n";
            var buid = System.Text.RegularExpressions.Regex.Match((await Run($"APPEND {box} {{{b64.Length}+}}\r\n{b64}"))[^1], @"APPENDUID \d+ (\d+)").Groups[1].Value;
            var part = Signed(await Run($"GENURLAUTH \"imap://tuan@bluemail.test@imap.test/{box}/;uid={buid}/;section=1;urlauth=user+tuan@bluemail.test\" INTERNAL"));
            var bin = await Run($"URLFETCH (\"{part}\" BINARY BODYPARTSTRUCTURE) (\"{part}\" BODY) (\"{mine[..^4]}0000\" BINARY)");
            string.Join("\n", bin).Should().Contain("(BODYPARTSTRUCTURE (\"TEXT\" \"X-MINE\" NIL NIL NIL \"7BIT\" 11 0 ", "with BINARY it describes the decoded part").And.Contain("(BINARY {11}\nhello world)")
                .And.Contain("(BODY {16}\naGVsbG8gd29ybGQ=)");
            bin.Should().Contain(l => l.EndsWith(" NIL", StringComparison.Ordinal), "a forged token gets nothing here either");
            (await Run($"URLFETCH (\"{part}\" BODY BINARY)"))[^1].Should().Contain(" BAD");

            // Another person of the organisation: only the authuser URL works for them.
            await RawImapAsync("quang@bluemail.test", "qqqq wwww eeee rrrr", async Other =>
            {
                var theirs = await Other($"URLFETCH \"{anyone}\" \"{mine}\"");
                theirs.Should().Contain("secret body");
                theirs.Should().Contain(l => l.EndsWith(" NIL", StringComparison.Ordinal), "user+tuan is for tuan only");
            });

            (await Run($"RESETKEY {box} INTERNAL"))[^1].Should().Contain(" OK");
            (await Run($"URLFETCH \"{mine}\""))[0].Should().EndWith(" NIL", "RESETKEY made the old URLs worthless");
            (await Run($"DELETE {box}"))[^1].Should().Contain(" OK");
        });

    /// <summary>An IMAP session in this process over TLS, signed in with an app password; the body sends raw commands.</summary>
    private Task RawImapAsync(string email, string appPassword, Func<Func<string, Task<List<string>>>, Task> body) =>
        RawImapAsync(email, appPassword, (run, _) => body(run));

    /// <summary>As above; the body can also wait for a line the server sends on its own (null when none came in time).</summary>
    private async Task RawImapAsync(string email, string appPassword, Func<Func<string, Task<List<string>>>, Func<TimeSpan, Task<string?>>, Task> body)
    {
        var logins = Logins();
        var registry = new ImapSessionRegistry(logins, stack.Api.Services.GetRequiredService<IConnectionMultiplexer>());
        using var rsa = RSA.Create(2048);
        using var self = new CertificateRequest("CN=imap.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pkcs12), null);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync();
            var session = new ImapSession(accepted.GetStream(), implicitTls: true, IPAddress.Loopback, stack.Api.Services,
                new ImapServerOptions { Hostname = "imap.test" }, () => cert, logins, registry, NullLogger.Instance);
            await session.RunAsync(default);
        });

        await AppPasswordAsync(email, appPassword);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        await using var tls = new System.Net.Security.SslStream(tcp.GetStream(), false, (_, c, _, _) => c is not null && c.GetCertHashString() == cert.GetCertHashString());
        await tls.AuthenticateAsClientAsync("imap.test");
        using var reader = new StreamReader(tls, System.Text.Encoding.UTF8);
        await reader.ReadLineAsync(); // greeting
        var n = 0;
        async Task<List<string>> Run(string command)
        {
            var tag = "t" + ++n;
            await tls.WriteAsync(System.Text.Encoding.UTF8.GetBytes(tag + " " + command + "\r\n"));
            await tls.FlushAsync();
            var lines = new List<string>();
            while (await reader.ReadLineAsync() is { } line)
            {
                lines.Add(line);
                if (line.StartsWith(tag + " ", StringComparison.Ordinal))
                {
                    break;
                }
            }

            return lines;
        }

        async Task<string?> Unsolicited(TimeSpan wait)
        {
            var next = reader.ReadLineAsync();
            if (await Task.WhenAny(next, Task.Delay(wait)) != next)
            {
                throw new TimeoutException("No line from the server within " + wait);
            }

            return await next;
        }

        (await Run($"LOGIN {email} {appPassword.Replace(" ", "", StringComparison.Ordinal)}"))[^1].Should().StartWith("t1 OK");
        await body(Run, Unsolicited);
        await Run("LOGOUT");
        await server;
        listener.Stop();
    }

    [Fact]
    public async Task Append_to_a_full_mailbox_answers_overquota() =>
        await RawImapAsync("tuan@bluemail.test", "tuan tuan tuan tuan", async Run =>
        {
            // BUG-220: mail programs added mail past the quota, which only incoming mail checked.
            await using var scope = stack.ApiScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerKind == BlueMail.Domain.Mail.MailboxOwnerKind.User && m.DeletedAt == null
                && db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == "tuan@bluemail.test")).Select(m => new { m.Id, m.QuotaBytes }).FirstAsync();
            var msg = $"From: a@doitac.test\r\nSubject: full\r\nMessage-ID: <{Guid.NewGuid()}@t>\r\n\r\nfull\r\n";
            try
            {
                await db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.QuotaBytes, 1L));
                (await Run($"APPEND INBOX {{{System.Text.Encoding.UTF8.GetByteCount(msg)}+}}\r\n{msg}"))[^1].Should().Contain(" NO [OVERQUOTA]");
            }
            finally
            {
                await db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.QuotaBytes, mailbox.QuotaBytes));
            }
        });
}
