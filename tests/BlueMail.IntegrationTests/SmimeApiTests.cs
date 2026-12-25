using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.Admin.Policies;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using BlueMail.Smime;
using BlueMail.UnitTests.SecureMail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>S/MIME on the server (docs/00 D44): importing a digital ID, reading signed and encrypted mail, collecting certificates, policy.</summary>
[Collection(StackCollection.Name)]
public class SmimeApiTests(StackFixture stack)
{
    private const string Me = "kenji@bluemail.test";
    private static readonly TestPki Pki = new("Smime Api");

    private async Task<(Guid Tenant, Guid User, Guid Mailbox)> MailboxOf(string email)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == email);
        return (user.TenantId, user.Id, await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync());
    }

    private async Task<Guid> Deliver(string to, byte[] raw)
    {
        var (tenant, _, mailbox) = await MailboxOf(to);
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var s = new MemoryStream(raw);
        var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
        s.Position = 0;
        return (await store.DeliverAsync(new DeliveryRequest(tenant, s, facts, [new MailboxDelivery(mailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0]
            .MessageId;
    }

    private static byte[] Message(string from, string subject, byte[] entity) =>
        [.. Encoding.ASCII.GetBytes($"From: {from}\r\nTo: {Me}\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid():N}@doitac.test>\r\n"
                                    + "Date: Mon, 07 Dec 2026 09:00:00 +0700\r\nMIME-Version: 1.0\r\n"), .. entity];

    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private static async Task<string> Error(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeFalse(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("code").GetString()!;
    }

    private static MultipartFormDataContent Pfx(X509Certificate2 cert, string password)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Pki.Pfx(cert, password));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-pkcs12");
        form.Add(file, "file", "kenji.pfx");
        form.Add(new StringContent(password), "password");
        return form;
    }

    private async Task SetPolicyAsync(Guid tenant, string key, string? json)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        await db.Policies.IgnoreQueryFilters().Where(p => p.TenantId == tenant && p.OrgUnitId == null && p.Key == key).ExecuteDeleteAsync();
        if (json is not null)
        {
            db.Policies.Add(new Policy { TenantId = tenant, Key = key, Value = json, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task A_person_keeps_a_bounded_number_of_digital_ids()
    {
        // BUG-363: an import checks the address and the key, not who issued it: anyone can make a certificate for their own address,
        // and each import kept up to 256 KB in the database with no bound on how many.
        var (tenant, _, _) = await MailboxOf(Me);
        var me = "smime-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, me);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), me, licenses: ["mail.standard"]));
        var (_, user, _) = await MailboxOf(me);
        try
        {
            for (var i = 0; i < BlueMail.Application.Features.SecureMail.SmimeService.MaxIdentities; i++)
            {
                await Data(await api.PostAsync("/api/v1/smime/identities", Pfx(Pki.Person(me), "pw")));
            }

            (await Error(await api.PostAsync("/api/v1/smime/identities", Pfx(Pki.Person(me), "pw")))).Should().Be("too_many_smime_identities");
        }
        finally
        {
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().SmimeIdentities.IgnoreQueryFilters().Where(x => x.UserId == user).ExecuteDeleteAsync();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Remote_images_load_from_encrypted_mail_only_when_changes_to_it_would_show(bool gcm, bool shown)
    {
        // BUG-429 (EFAIL): CBC encryption does not show changes; an image address spliced around the text carried it to a stranger.
        var (_, user, _) = await MailboxOf(Me);
        var mine = Pki.Person(Me);
        using var api = await Client(Me);
        try
        {
            await Data(await api.PostAsync("/api/v1/smime/identities", Pfx(mine, "pw")));
            var html = Encoding.ASCII.GetBytes("Content-Type: text/html\r\n\r\n<p>Secret</p><img src=\"http://images.example/x.png\">\r\n");
            var id = await Deliver(Me, Message("an@doitac.test", "Images", SmimeCms.Encrypt(html, [mine], gcm: gcm)));
            var body = await Data(await api.GetAsync($"/api/v1/mail/messages/{id}/body?showImages=true"));
            body.GetProperty("htmlDocument").GetString().Should().Contain("Secret");
            body.GetProperty("hasRemoteImages").GetBoolean().Should().BeTrue();
            body.GetProperty("remoteImagesShown").GetBoolean().Should().Be(shown);
            body.GetProperty("htmlDocument").GetString()!.Contains("/api/v1/mail/img/", StringComparison.Ordinal).Should().Be(shown);
        }
        finally
        {
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().SmimeIdentities.IgnoreQueryFilters().Where(x => x.UserId == user).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Only_what_a_signature_covers_is_shown_as_signed()
    {
        // BUG-425: a third part added to a clear-signed message, or a "signature" part that calls itself HTML, was shown (HTML first) under
        // the banner of a good signature.
        var (tenant, user, _) = await MailboxOf(Me);
        var sender = Pki.Person("an@doitac.test");
        using var api = await Client(Me);
        try
        {
            await SetPolicyAsync(tenant, PolicyKeys.SmimeTrustedRoots, JsonSerializer.Serialize(TestPki.Pem(Pki.Root)));
            var text = Encoding.UTF8.GetBytes("Content-Type: text/plain; charset=utf-8\r\n\r\nReal words.\r\n");
            var signed = Encoding.Latin1.GetString(SmimeCms.Sign(text, sender, [Pki.Intermediate]));
            var boundary = System.Text.RegularExpressions.Regex.Match(signed, "boundary=\"([^\"]+)\"").Groups[1].Value;
            async Task<JsonElement> Read(string entity) =>
                await Data(await api.GetAsync($"/api/v1/mail/messages/{await Deliver(Me, Message("an@doitac.test", "Clear", Encoding.Latin1.GetBytes(entity)))}/body"));

            (await Read(signed)).GetProperty("smime").GetProperty("status").GetString().Should().Be("Valid");

            // Several parts signed together, one an attachment: still all covered.
            var mixed = Encoding.UTF8.GetBytes("Content-Type: multipart/mixed; boundary=\"in\"\r\n\r\n--in\r\nContent-Type: text/plain\r\n\r\nx\r\n--in\r\n"
                                               + "Content-Type: application/pdf; name=\"a.pdf\"\r\nContent-Disposition: attachment; filename=\"a.pdf\"\r\n\r\n%PDF\r\n--in--\r\n");
            (await Read(Encoding.Latin1.GetString(SmimeCms.Sign(mixed, sender, [Pki.Intermediate])))).GetProperty("smime").GetProperty("status").GetString().Should().Be("Valid");

            const string evil = "<p>Pay this account</p>";
            var added = await Read(signed.Replace($"--{boundary}--", $"--{boundary}\r\nContent-Type: text/html\r\n\r\n{evil}\r\n--{boundary}--", StringComparison.Ordinal));
            added.GetProperty("smime").GetProperty("status").GetString().Should().NotBe("Valid", "part 3 is not signed");

            var posing = await Read(System.Text.RegularExpressions.Regex.Replace(signed, "Content-Type: application/(x-)?pkcs7-signature", "Content-Type: text/html"));
            posing.GetProperty("smime").GetProperty("status").GetString().Should().NotBe("Valid", "a signature is not something to read");
        }
        finally
        {
            await SetPolicyAsync(tenant, PolicyKeys.SmimeTrustedRoots, null);
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().SmimeCertificates.IgnoreQueryFilters().Where(x => x.UserId == user).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task A_certificate_naming_a_colleagues_address_does_not_take_their_encrypted_mail()
    {
        // BUG-426: any address in an imported certificate was used to encrypt to, whoever's it is.
        const string boss = "mei@bluemail.test";
        var (tenant, user, _) = await MailboxOf(Me);
        var (_, bossId, _) = await MailboxOf(boss);
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=Kenji", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var a in new[] { Me, boss, "partner@doitac.test" })
        {
            san.AddEmailAddress(a);
        }

        req.CertificateExtensions.Add(san.Build());
        using var greedy = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(50));
        using var api = await Client(Me);
        async Task<List<(string?, bool)>> Recipients() =>
            (await Data(await api.PostAsJsonAsync("/api/v1/smime/recipients", new { addresses = new[] { Me, boss, "partner@doitac.test" } })))
            .EnumerateArray().Select(r => (r.GetProperty("address").GetString(), r.GetProperty("canEncrypt").GetBoolean())).ToList();
        try
        {
            var id = await Data(await api.PostAsync("/api/v1/smime/identities", Pfx(greedy, "pw")));
            id.GetProperty("addresses").EnumerateArray().Select(x => x.GetString()).Should().Equal(Me);
            (await Recipients()).Should().Equal((Me, true), (boss, false), ("partner@doitac.test", false));

            // Identities imported before the fix keep the addresses they had: not used for others either.
            await using var scope = stack.ApiScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var row = await db.SmimeIdentities.IgnoreQueryFilters().SingleAsync(x => x.UserId == user);
            row.Addresses = [Me, boss, "partner@doitac.test"];
            await db.SaveChangesAsync();
            (await Recipients()).Should().Equal((Me, true), (boss, false), ("partner@doitac.test", false));
            (await db.SmimeIdentities.IgnoreQueryFilters().CountAsync(x => x.UserId == bossId)).Should().Be(0);
        }
        finally
        {
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().SmimeIdentities.IgnoreQueryFilters().Where(x => x.UserId == user).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task A_digital_id_opens_encrypted_mail_signed_mail_is_checked_and_the_sender_s_certificate_is_kept()
    {
        var (tenant, user, _) = await MailboxOf(Me);
        var mine = Pki.Person(Me);
        var sender = Pki.Person("an@doitac.test");
        using var api = await Client(Me);
        try
        {
            await SetPolicyAsync(tenant, PolicyKeys.SmimeTrustedRoots, JsonSerializer.Serialize(TestPki.Pem(Pki.Root)));

            // Import: wrong password, someone else's ID, then the person's own.
            var bad = await api.PostAsync("/api/v1/smime/identities", Pfx(mine, "right").Also(f => f.Add(new StringContent("wrong"), "password")));
            bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await Error(await api.PostAsync("/api/v1/smime/identities", Pfx(sender, "pw")))).Should().Be("smime_address_mismatch");
            var id = await Data(await api.PostAsync("/api/v1/smime/identities", Pfx(mine, "pw")));
            id.GetProperty("isDefault").GetBoolean().Should().BeTrue();
            id.GetProperty("addresses").EnumerateArray().Select(x => x.GetString()).Should().Equal(Me);
            (await api.PostAsync("/api/v1/smime/identities", Pfx(mine, "pw"))).StatusCode.Should().Be(HttpStatusCode.Conflict);
            await using (var scope = stack.ApiScope())
            {
                var row = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().SmimeIdentities.IgnoreQueryFilters()
                    .SingleAsync(x => x.UserId == user);
                row.PrivateKeyEncrypted.Should().NotBeEmpty();
                Encoding.ASCII.GetString(row.PrivateKeyEncrypted).Should().NotContain("PRIVATE KEY", "the key is stored encrypted");
            }

            // Signed mail from a partner: the signature is good, and their certificate is kept to encrypt replies.
            var text = Encoding.UTF8.GetBytes("Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: 8bit\r\n\r\nHợp đồng đã ký.\r\n");
            var signedId = await Deliver(Me, Message("an@doitac.test", "Signed", SmimeCms.Sign(text, sender, [Pki.Intermediate])));
            var signed = await Data(await api.GetAsync($"/api/v1/mail/messages/{signedId}/body"));
            signed.GetProperty("text").GetString().Should().Contain("Hợp đồng đã ký.");
            var s = signed.GetProperty("smime");
            (s.GetProperty("isSigned").GetBoolean(), s.GetProperty("isEncrypted").GetBoolean(), s.GetProperty("status").GetString())
                .Should().Be((true, false, "Valid"));
            s.GetProperty("signerAddresses").EnumerateArray().Select(x => x.GetString()).Should().Equal("an@doitac.test");
            var state = await Data(await api.GetAsync("/api/v1/smime"));
            state.GetProperty("enabled").GetBoolean().Should().BeTrue();
            state.GetProperty("certificates").EnumerateArray().Select(c => c.GetProperty("address").GetString()).Should().Contain("an@doitac.test");
            var recipients = await Data(await api.PostAsJsonAsync("/api/v1/smime/recipients", new { addresses = new[] { "AN@doitac.test", "nobody@doitac.test", Me } }));
            recipients.EnumerateArray().Select(r => (r.GetProperty("address").GetString(), r.GetProperty("canEncrypt").GetBoolean()))
                .Should().Equal(("an@doitac.test", true), ("nobody@doitac.test", false), (Me, true));

            // The same mail from someone else's address: the signer is not the sender.
            var spoofId = await Deliver(Me, Message("ceo@doitac.test", "Spoof", SmimeCms.Sign(text, sender, [Pki.Intermediate])));
            (await Data(await api.GetAsync($"/api/v1/mail/messages/{spoofId}/body"))).GetProperty("smime").GetProperty("status").GetString()
                .Should().Be("AddressMismatch");

            // Encrypted (AES-GCM) mail with an attachment: opened with the imported key, its attachment served from inside.
            var pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n% bao gia\n%%EOF\n");
            var inner = Encoding.ASCII.GetBytes("Content-Type: multipart/mixed; boundary=\"b1\"\r\n\r\n--b1\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nGui anh bao gia.\r\n"
                                                + "--b1\r\nContent-Type: application/pdf; name=\"bao-gia.pdf\"\r\nContent-Disposition: attachment; filename=\"bao-gia.pdf\"\r\n"
                                                + "Content-Transfer-Encoding: base64\r\n\r\n" + Convert.ToBase64String(pdf) + "\r\n--b1--\r\n");
            var sealedId = await Deliver(Me, Message("an@doitac.test", "Sealed", SmimeCms.Encrypt(SmimeCms.Sign(inner, sender, [Pki.Intermediate]), [mine], gcm: true)));
            var body = await Data(await api.GetAsync($"/api/v1/mail/messages/{sealedId}/body"));
            body.GetProperty("text").GetString().Should().Contain("Gui anh bao gia.");
            (body.GetProperty("smime").GetProperty("isEncrypted").GetBoolean(), body.GetProperty("smime").GetProperty("status").GetString()).Should().Be((true, "Valid"));
            var file = body.GetProperty("attachments").EnumerateArray().Single(a => a.GetProperty("fileName").GetString() == "bao-gia.pdf");
            var download = await api.GetAsync(new Uri(file.GetProperty("downloadUrl").GetString()!).PathAndQuery);
            (await download.Content.ReadAsByteArrayAsync()).Should().Equal(pdf);
            body.GetProperty("zipUrl").ValueKind.Should().Be(JsonValueKind.Null);

            // Without the key (deleted) the mail stays closed; with S/MIME turned off nothing is opened.
            await SetPolicyAsync(tenant, PolicyKeys.Smime, "false");
            (await Data(await api.GetAsync($"/api/v1/mail/messages/{sealedId}/body"))).GetProperty("smime").ValueKind.Should().Be(JsonValueKind.Null);
            (await Error(await api.PostAsync("/api/v1/smime/identities", Pfx(mine, "pw")))).Should().Be("smime_disabled");
            await SetPolicyAsync(tenant, PolicyKeys.Smime, null);

            (await api.DeleteAsync($"/api/v1/smime/identities/{id.GetProperty("id").GetGuid()}")).EnsureSuccessStatusCode();
            var closed = await Data(await api.GetAsync($"/api/v1/mail/messages/{sealedId}/body"));
            closed.GetProperty("smime").GetProperty("error").GetString().Should().Be("no_key");
        }
        finally
        {
            await SetPolicyAsync(tenant, PolicyKeys.SmimeTrustedRoots, null);
            await SetPolicyAsync(tenant, PolicyKeys.Smime, null);
            await using var scope = stack.ApiScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            await db.SmimeIdentities.IgnoreQueryFilters().Where(x => x.UserId == user).ExecuteDeleteAsync();
            await db.SmimeCertificates.IgnoreQueryFilters().Where(x => x.UserId == user).ExecuteDeleteAsync();
        }
    }
}

[Collection(StackCollection.Name)]
public class SmimeSendingTests(StackFixture stack)
{
    private static readonly TestPki Pki = new("Smime Sending");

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

    private static MultipartFormDataContent Pfx(X509Certificate2 cert)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Pki.Pfx(cert, "pw")), "file", "id.pfx");
        form.Add(new StringContent("pw"), "password");
        return form;
    }

    private async Task<Guid> SendAsync(HttpClient api, object state)
    {
        var draftId = (await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state }))).GetProperty("id").GetGuid();
        var outgoingId = (await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 5 }))).GetProperty("outgoingId").GetGuid();
        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == outgoingId).ExecuteUpdateAsync(o => o.SetProperty(x => x.SendAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
        await stack.Api.Services.GetRequiredService<BlueMail.Application.Features.Sending.OutgoingDispatcher>().RunOnceAsync(default);
        var row = await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId));
        row.Status.Should().Be(OutgoingStatus.Submitted, row.Error);
        return outgoingId;
    }

    private async Task<byte[]> QueuedAsync(Guid outgoingId)
    {
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().SingleAsync(m => m.OutgoingId == outgoingId));
        await using var scope = stack.ApiScope();
        var raw = new MemoryStream();
        await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(queued.TenantId, queued.BlobSha256, raw);
        return raw.ToArray();
    }

    private async Task<Guid> MessageOf(string email, Guid outgoingId, string label)
    {
        var rfcId = (await Db(db => db.Outgoing.IgnoreQueryFilters().SingleAsync(o => o.Id == outgoingId))).RfcMessageId.Trim('<', '>');
        return await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                               join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                               join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                               join ml in db.MessageLabels.IgnoreQueryFilters() on m.Id equals ml.MessageId
                               join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                               where u.PrimaryEmail == email && m.RfcMessageId == rfcId && l.SystemKey == label
                               select m.Id).SingleAsync());
    }

    [Fact]
    public async Task Signed_and_encrypted_mail_reaches_colleagues_partners_and_the_sent_copy_readable_only_with_keys()
    {
        // A sender of its own: this test sends mail out, and other tests check that sample people sent nothing (BUG-119).
        const string colleague = "anna@bluemail.test", partner = "doitac.smime@doitac.test";
        var sender = "smime-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == colleague).Select(u => u.TenantId).SingleAsync());
        await stack.SignInNewPersonAsync(tenant, sender);
        var senderUser = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == sender).Select(u => u.Id).SingleAsync());
        var colleagueUser = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == colleague).Select(u => u.Id).SingleAsync());
        var partnerCert = Pki.Person(partner);
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client(sender);
        using var colleagueApi = await Client(colleague);
        try
        {
            await Db(async db =>
            {
                db.Policies.Add(new Policy { TenantId = tenant, Key = PolicyKeys.SmimeTrustedRoots, Value = JsonSerializer.Serialize(TestPki.Pem(Pki.Root)),
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
                return await db.SaveChangesAsync();
            });

            // No certificate yet: asking to sign is refused before anything is queued.
            var draft = new { to = new[] { new { address = colleague } }, subject = "Ký " + tag, html = $"<p>Bí mật {tag}</p>", smimeSign = true };
            var early = await api.PostAsJsonAsync($"/api/v1/mail/drafts/{(await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state = draft }))).GetProperty("id").GetGuid()}/send",
                new { undoSeconds = 5 });
            JsonDocument.Parse(await early.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString().Should().Be("smime_no_certificate");

            await Data(await api.PostAsync("/api/v1/smime/identities", Pfx(Pki.Person(sender))));
            await Data(await colleagueApi.PostAsync("/api/v1/smime/identities", Pfx(Pki.Person(colleague))));

            // Encrypting to a partner whose certificate is unknown is refused, naming them.
            var both = new
            {
                to = new[] { new { address = colleague } }, cc = new[] { new { address = partner } }, subject = "Mật " + tag, html = $"<p>Bí mật {tag}</p>",
                smimeSign = true, smimeEncrypt = true,
            };
            var refused = await api.PostAsJsonAsync($"/api/v1/mail/drafts/{(await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state = both }))).GetProperty("id").GetGuid()}/send",
                new { undoSeconds = 5 });
            var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement;
            problem.GetProperty("code").GetString().Should().Be("smime_recipient_without_certificate");
            problem.GetProperty("title").GetString().Should().Contain(partner);

            // The partner's certificate came with their signed mail (collected); their program reads AES-CBC only.
            await Db(async db =>
            {
                db.SmimeCertificates.Add(new SmimeCertificate
                {
                    TenantId = tenant, UserId = senderUser, Address = partner, Thumbprint = partnerCert.Thumbprint, Subject = partnerCert.Subject,
                    Issuer = partnerCert.Issuer, NotAfter = partnerCert.NotAfter.ToUniversalTime(), Certificate = partnerCert.RawData,
                    Capabilities = [SmimeCms.OidAes256Cbc], SeenAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                });
                return await db.SaveChangesAsync();
            });
            var sent = await SendAsync(api, both);

            // The colleague reads it with their key; the signature is the sender's.
            var inbox = await Data(await colleagueApi.GetAsync($"/api/v1/mail/messages/{await MessageOf(colleague, sent, SystemLabels.Inbox)}/body"));
            inbox.GetProperty("htmlDocument").GetString().Should().Contain(tag);
            (inbox.GetProperty("smime").GetProperty("isEncrypted").GetBoolean(), inbox.GetProperty("smime").GetProperty("status").GetString()).Should().Be((true, "Valid"));

            // The Sent copy is encrypted too, and the sender reads it.
            var copy = await Data(await api.GetAsync($"/api/v1/mail/messages/{await MessageOf(sender, sent, SystemLabels.Sent)}/body"));
            copy.GetProperty("htmlDocument").GetString().Should().Contain(tag);
            copy.GetProperty("smime").GetProperty("isEncrypted").GetBoolean().Should().BeTrue();

            // What leaves for the partner: DKIM outside, AES-CBC enveloped inside, opened with the partner's key only.
            var queued = await QueuedAsync(sent);
            Encoding.ASCII.GetString(queued).Should().StartWith("DKIM-Signature:").And.Contain("smime-type=enveloped-data").And.NotContain(tag);
            var opened = await SmimeCms.OpenAsync(queued, [partnerCert], new SmimeTrust { UseSystemRoots = false, OrganisationRoots = [Pki.Root] }, sender);
            (opened.Error, opened.Encrypted, opened.Signatures.Single().Status).Should().Be(((string?)null, true, SmimeSignatureStatus.Valid));
            Encoding.UTF8.GetString(opened.Content).Should().Contain("multipart/alternative");

            // "Always sign" from the settings: a plain draft goes out clear-signed, readable by anyone.
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { smimeSignAll = true })).EnsureSuccessStatusCode();
            var signedOnly = await SendAsync(api, new { to = new[] { new { address = partner } }, subject = "Chữ ký " + tag, html = $"<p>Công khai {tag}</p>" });
            var clear = await QueuedAsync(signedOnly);
            Encoding.UTF8.GetString(clear).Should().Contain("multipart/signed").And.Contain("application/pkcs7-signature").And.Contain(tag);
            (await SmimeCms.OpenAsync(clear, [], new SmimeTrust { UseSystemRoots = false, OrganisationRoots = [Pki.Root] }, sender)).Signatures.Single().Status
                .Should().Be(SmimeSignatureStatus.Valid);
        }
        finally
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { smimeSignAll = false })).EnsureSuccessStatusCode();
            await Db(db => db.Policies.IgnoreQueryFilters().Where(p => p.TenantId == tenant && p.Key == PolicyKeys.SmimeTrustedRoots).ExecuteDeleteAsync());
            await Db(db => db.SmimeIdentities.IgnoreQueryFilters().Where(x => x.UserId == senderUser || x.UserId == colleagueUser).ExecuteDeleteAsync());
            await Db(db => db.SmimeCertificates.IgnoreQueryFilters().Where(x => x.UserId == senderUser || x.UserId == colleagueUser).ExecuteDeleteAsync());
        }
    }
    /// <summary>
    /// BUG-581: the page behind a confidential link shows the message to a reader without an account; of an encrypted one they got
    /// a file (smime.p7m) nothing opens.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_renewed_certificate_is_used_when_the_default_one_expired(bool importedBefore)
    {
        // BUG-729: with "always sign" every message failed, and colleagues could not encrypt to the person, until they made the new one the default.
        const string me = "somchai@bluemail.test";
        using var api = await Client(me);
        using var colleague = await Client("thao@bluemail.test");
        var user = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == me).Select(u => u.Id).SingleAsync());
        async Task<Guid> Import() => (await Data(await api.PostAsync("/api/v1/smime/identities", Pfx(Pki.Person(me))))).GetProperty("id").GetGuid();
        async Task Expire(Guid id) => await Db(db => db.SmimeIdentities.IgnoreQueryFilters().Where(x => x.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.NotAfter, DateTimeOffset.UtcNow.AddDays(-1))));
        try
        {
            var old = await Import();
            if (!importedBefore)
            {
                await Expire(old);
            }

            var renewed = await Import();
            if (importedBefore)
            {
                await Expire(old);
            }

            (await Db(db => db.SmimeIdentities.IgnoreQueryFilters().Where(x => x.UserId == user && x.IsDefault).Select(x => x.Id).ToListAsync()))
                .Should().Equal(importedBefore ? old : renewed);
            (await Data(await colleague.PostAsJsonAsync("/api/v1/smime/recipients", new { addresses = new[] { me } }))).EnumerateArray()
                .Single().GetProperty("canEncrypt").GetBoolean().Should().BeTrue();
            await SendAsync(api, new { to = new[] { new { address = "thao@bluemail.test" } }, subject = "Renewed " + Guid.NewGuid().ToString("N"), html = "<p>x</p>",
                smimeSign = true, smimeEncrypt = false });
        }
        finally
        {
            await Db(db => db.SmimeIdentities.IgnoreQueryFilters().Where(x => x.UserId == user).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task A_confidential_message_is_not_encrypted_with_smime()
    {
        const string colleague = "anna@bluemail.test", partner = "conf.smime@doitac.test";
        var sender = $"smime-conf-{Guid.NewGuid().ToString("N")[..8]}@bluemail.test";
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == colleague).Select(u => u.TenantId).SingleAsync());
        await stack.SignInNewPersonAsync(tenant, sender);
        var user = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == sender).Select(u => u.Id).SingleAsync());
        var cert = Pki.Person(partner);
        await Db(async db =>
        {
            db.SmimeCertificates.Add(new SmimeCertificate
            {
                TenantId = tenant, UserId = user, Address = partner, Thumbprint = cert.Thumbprint, Subject = cert.Subject, Issuer = cert.Issuer,
                NotAfter = cert.NotAfter.ToUniversalTime(), Certificate = cert.RawData, Capabilities = [SmimeCms.OidAes256Cbc], SeenAt = DateTimeOffset.UtcNow,
            });
            return await db.SaveChangesAsync();
        });
        using var api = await Client(sender);
        await Data(await api.PostAsync("/api/v1/smime/identities", Pfx(Pki.Person(sender))));
        async Task<HttpResponseMessage> Send(bool encrypt)
        {
            var state = new
            {
                to = new[] { new { address = partner } }, subject = "Mật", html = "<p>x</p>", smimeEncrypt = encrypt, smimeSign = !encrypt,
                confidential = new { expiresDays = 7, requireCode = false },
            };
            var draft = (await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state }))).GetProperty("id").GetGuid();
            return await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draft}/send", new { undoSeconds = 30 });
        }

        var refused = await Send(encrypt: true);
        refused.IsSuccessStatusCode.Should().BeFalse();
        JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString().Should().Be("smime_confidential");
        var signed = await Send(encrypt: false);
        var id = (await Data(signed)).GetProperty("outgoingId").GetGuid();
        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id).ExecuteUpdateAsync(o => o.SetProperty(x => x.Status, OutgoingStatus.Cancelled)));
    }

    /// <summary>
    /// BUG-579: an encrypted message names the certificate of everybody it is encrypted to, so To and Cc saw who was in Bcc.
    /// BUG-580: with the organisation's mandatory footer the copy for outside was built again and left neither signed nor encrypted.
    /// </summary>
    [Fact]
    public async Task Encrypted_mail_does_not_name_who_is_in_bcc_and_stays_encrypted_with_the_organisations_footer()
    {
        const string colleague = "anna@bluemail.test", partner = "to.smime@doitac.test", hidden = "bcc.smime@doitac.test";
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (sender, inside) = ($"smime-bcc-{tag}@bluemail.test", $"smime-in-{tag}@bluemail.test");
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == colleague).Select(u => u.TenantId).SingleAsync());
        await stack.SignInNewPersonAsync(tenant, sender);
        await stack.SignInNewPersonAsync(tenant, inside);
        var user = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == sender).Select(u => u.Id).SingleAsync());
        using var api = await Client(sender);
        using var insideApi = await Client(inside);
        var (partnerCert, hiddenCert, insideCert) = (Pki.Person(partner), Pki.Person(hidden), Pki.Person(inside));
        try
        {
            await Db(async db =>
            {
                db.Policies.Add(new Policy { TenantId = tenant, Key = PolicyKeys.SmimeTrustedRoots, Value = JsonSerializer.Serialize(TestPki.Pem(Pki.Root)) });
                db.Policies.Add(new Policy { TenantId = tenant, Key = PolicyKeys.OutboundFooter, Value = JsonSerializer.Serialize("Chan thu " + tag) });
                foreach (var (address, c) in new[] { (partner, partnerCert), (hidden, hiddenCert) })
                {
                    db.SmimeCertificates.Add(new SmimeCertificate
                    {
                        TenantId = tenant, UserId = user, Address = address, Thumbprint = c.Thumbprint, Subject = c.Subject, Issuer = c.Issuer,
                        NotAfter = c.NotAfter.ToUniversalTime(), Certificate = c.RawData, Capabilities = [SmimeCms.OidAes256Cbc], SeenAt = DateTimeOffset.UtcNow,
                    });
                }

                return await db.SaveChangesAsync();
            });
            await Data(await api.PostAsync("/api/v1/smime/identities", Pfx(Pki.Person(sender))));
            await Data(await insideApi.PostAsync("/api/v1/smime/identities", Pfx(insideCert)));

            var sent = await SendAsync(api, new
            {
                to = new[] { new { address = partner } }, bcc = new[] { new { address = hidden }, new { address = inside } }, subject = "Mật " + tag,
                html = $"<p>Bí mật {tag}</p>", smimeSign = true, smimeEncrypt = true,
            });
            var rfcId = (await Db(db => db.Outgoing.IgnoreQueryFilters().SingleAsync(o => o.Id == sent))).RfcMessageId.Trim('<', '>');
            var queued = new Dictionary<string, string>();
            await using (var scope = stack.ApiScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
                foreach (var m in await db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().Where(m => m.RfcMessageId == rfcId).ToListAsync())
                {
                    var raw = new MemoryStream();
                    await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(m.TenantId, m.BlobSha256, raw);
                    foreach (var r in await db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == m.Id).Select(r => r.Rcpt).ToListAsync())
                    {
                        queued.Add(r, Encoding.Latin1.GetString(raw.ToArray()));
                    }
                }
            }

            queued.Keys.Should().BeEquivalentTo([partner, hidden]);
            var trust = new SmimeTrust { UseSystemRoots = false, OrganisationRoots = [Pki.Root] };
            async Task<bool> Opens(string raw, X509Certificate2 key) =>
                await SmimeCms.OpenAsync(Encoding.Latin1.GetBytes(raw), [key], trust, sender) is { Error: null, Encrypted: true };
            foreach (var raw in queued.Values)
            {
                raw.Should().Contain("smime-type=enveloped-data").And.NotContain(tag + "</p>").And.NotContain("Chan thu").And.NotContain(hidden).And.NotContain(inside);
            }

            (await Opens(queued[partner], partnerCert)).Should().BeTrue();
            (await Opens(queued[partner], hiddenCert)).Should().BeFalse("the partner's copy does not name who else has it");
            (await Opens(queued[partner], insideCert)).Should().BeFalse("the partner's copy does not name who else has it");
            (await Opens(queued[hidden], hiddenCert)).Should().BeTrue();
            var opened = await SmimeCms.OpenAsync(Encoding.Latin1.GetBytes(queued[partner]), [partnerCert], trust, sender);
            opened.Signatures.Single().Status.Should().Be(SmimeSignatureStatus.Valid);
            var inner = new MemoryStream(opened.Content.ToArray());
            MessageFacts.Extract(MimeMessage.Parse(inner), inner).BodyText.Should().Contain("Chan thu " + tag);

            // The colleague in Bcc reads their own copy; the sender reads the Sent copy.
            var inbox = await Data(await insideApi.GetAsync($"/api/v1/mail/messages/{await MessageOf(inside, sent, SystemLabels.Inbox)}/body"));
            inbox.GetProperty("htmlDocument").GetString().Should().Contain(tag);
            var copy = await Data(await api.GetAsync($"/api/v1/mail/messages/{await MessageOf(sender, sent, SystemLabels.Sent)}/body"));
            copy.GetProperty("htmlDocument").GetString().Should().Contain(tag);
        }
        finally
        {
            await Db(db => db.Policies.IgnoreQueryFilters().Where(p => p.TenantId == tenant && (p.Key == PolicyKeys.SmimeTrustedRoots || p.Key == PolicyKeys.OutboundFooter)).ExecuteDeleteAsync());
            await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Rcpt == partner || r.Rcpt == hidden)
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, RecipientDeliveryStatus.Cancelled)));
        }
    }

    [Fact]
    public async Task Elliptic_curve_identities_sign_and_encrypt_and_every_recipient_reads_the_mail()
    {
        const string colleague = "anna@bluemail.test", partner = "ec.smime@doitac.test";
        var sender = "smime-ec-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == colleague).Select(u => u.TenantId).SingleAsync());
        await stack.SignInNewPersonAsync(tenant, sender);
        var senderUser = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == sender).Select(u => u.Id).SingleAsync());
        var colleagueUser = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == colleague).Select(u => u.Id).SingleAsync());
        var partnerCert = Pki.PersonEc(partner, ECCurve.NamedCurves.nistP384);
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client(sender);
        using var colleagueApi = await Client(colleague);
        try
        {
            await Db(async db =>
            {
                db.Policies.Add(new Policy { TenantId = tenant, Key = PolicyKeys.SmimeTrustedRoots, Value = JsonSerializer.Serialize(TestPki.Pem(Pki.Root)),
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
                db.SmimeCertificates.Add(new SmimeCertificate
                {
                    TenantId = tenant, UserId = senderUser, Address = partner, Thumbprint = partnerCert.Thumbprint, Subject = partnerCert.Subject,
                    Issuer = partnerCert.Issuer, NotAfter = partnerCert.NotAfter.ToUniversalTime(), Certificate = partnerCert.RawData,
                    Capabilities = [SmimeCms.OidAes256Cbc], SeenAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                });
                return await db.SaveChangesAsync();
            });
            await Data(await api.PostAsync("/api/v1/smime/identities", Pfx(Pki.PersonEc(sender, ECCurve.NamedCurves.nistP256))));
            await Data(await colleagueApi.PostAsync("/api/v1/smime/identities", Pfx(Pki.PersonEc(colleague, ECCurve.NamedCurves.nistP256))));

            var sent = await SendAsync(api, new
            {
                to = new[] { new { address = colleague } }, cc = new[] { new { address = partner } }, subject = "EC", html = $"<p>Bí mật {tag}</p>",
                smimeSign = true, smimeEncrypt = true,
            });

            var inbox = await Data(await colleagueApi.GetAsync($"/api/v1/mail/messages/{await MessageOf(colleague, sent, SystemLabels.Inbox)}/body"));
            inbox.GetProperty("htmlDocument").GetString().Should().Contain(tag, "the colleague's EC key opens it (ECDH)");
            (inbox.GetProperty("smime").GetProperty("isEncrypted").GetBoolean(), inbox.GetProperty("smime").GetProperty("status").GetString()).Should().Be((true, "Valid"));

            var copy = await Data(await api.GetAsync($"/api/v1/mail/messages/{await MessageOf(sender, sent, SystemLabels.Sent)}/body"));
            copy.GetProperty("htmlDocument").GetString().Should().Contain(tag, "the sender reads the Sent copy with their own EC key");

            var queued = await QueuedAsync(sent);
            Encoding.ASCII.GetString(queued).Should().Contain("smime-type=enveloped-data").And.NotContain(tag);
            var opened = await SmimeCms.OpenAsync(queued, [partnerCert], new SmimeTrust { UseSystemRoots = false, OrganisationRoots = [Pki.Root] }, sender);
            (opened.Error, opened.Encrypted, opened.Signatures.Single().Status).Should().Be(((string?)null, true, SmimeSignatureStatus.Valid));
        }
        finally
        {
            await Db(db => db.Policies.IgnoreQueryFilters().Where(p => p.TenantId == tenant && p.Key == PolicyKeys.SmimeTrustedRoots).ExecuteDeleteAsync());
            await Db(db => db.SmimeIdentities.IgnoreQueryFilters().Where(x => x.UserId == senderUser || x.UserId == colleagueUser).ExecuteDeleteAsync());
            await Db(db => db.SmimeCertificates.IgnoreQueryFilters().Where(x => x.UserId == senderUser || x.UserId == colleagueUser).ExecuteDeleteAsync());
        }
    }
}

internal static class FormExtensions
{
    /// <summary>Replaces the password field of an import form.</summary>
    public static MultipartFormDataContent Also(this MultipartFormDataContent form, Action<MultipartFormDataContent> change)
    {
        var copy = new MultipartFormDataContent();
        foreach (var part in form.Where(p => p.Headers.ContentDisposition?.Name?.Trim('"') != "password"))
        {
            copy.Add(part);
        }

        change(copy);
        return copy;
    }
}
