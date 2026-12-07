using System.Net;
using System.Net.Http.Json;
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
        var file = new ByteArrayContent(cert.Export(X509ContentType.Pkcs12, password));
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
