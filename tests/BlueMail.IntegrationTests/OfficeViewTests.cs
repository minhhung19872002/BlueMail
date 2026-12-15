using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.Mail;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>
/// Office attachments viewed in BlueOffice (docs/16 section 4): BlueMail is a read-only WOPI host. BlueOffice is a fake that
/// answers the WOPI discovery (view actions, an RSA proof key) and signs its calls the way WOPI prescribes.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class OfficeViewTests(StackFixture stack)
{
    private sealed class FakeOffice(RSA proofKey) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri!.ToString().Should().Be("https://office.test/hosting/discovery");
            var p = proofKey.ExportParameters(false);
            var xml = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <wopi-discovery>
                  <net-zone name="external-https">
                    <app name="Word"><action name="view" ext="docx" urlsrc="https://office.test/edit?action=view&amp;&lt;ui=UI_LLCC&amp;&gt;&lt;rs=DC_LLCC&amp;&gt;&lt;hid=HOST_SESSION_ID&amp;&gt;" />
                      <action name="edit" ext="docx" urlsrc="https://office.test/edit?action=edit&amp;" /></app>
                    <app name="Excel"><action name="view" ext="xlsx" urlsrc="https://office.test/edit?action=view&amp;" /></app>
                  </net-zone>
                  <proof-key value="x" modulus="{Convert.ToBase64String(p.Modulus!)}" exponent="{Convert.ToBase64String(p.Exponent!)}" />
                </wopi-discovery>
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "text/xml") });
        }
    }

    private async Task<DeliveredMessage> Deliver(string to, string raw)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == to);
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var s = new MemoryStream(Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n")));
        var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
        s.Position = 0;
        return (await store.DeliverAsync(new DeliveryRequest(user.TenantId, s, facts, [new MailboxDelivery(mailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0];
    }

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    /// <summary>A WOPI call as BlueOffice makes it: the access token in the query, the proof of token + URL + time in headers.</summary>
    private static HttpRequestMessage Wopi(string path, string token, RSA key, DateTime? at = null, bool proof = true)
    {
        var pathAndQuery = path + "?access_token=" + Uri.EscapeDataString(token);
        var request = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
        var ticks = (at ?? DateTime.UtcNow).Ticks;
        request.Headers.Add("X-WOPI-TimeStamp", ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (proof)
        {
            var data = WopiProof.Expected(token, StackFixture.WebUrl + pathAndQuery, ticks);
            request.Headers.Add("X-WOPI-Proof", Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)));
        }

        return request;
    }

    [Fact]
    public async Task An_office_attachment_opens_read_only_in_blueoffice_with_a_token_office_can_check_and_proof_of_every_call()
    {
        using var proofKey = RSA.Create(2048);
        var discovery = stack.Api.Services.GetRequiredService<OfficeDiscovery>();
        discovery.Handler = new FakeOffice(proofKey);
        await discovery.GetAsync(refresh: true, CancellationToken.None);
        try
        {
            var tag = Guid.NewGuid().ToString("N")[..8];
            var docx = Convert.ToBase64String(Encoding.UTF8.GetBytes("PK fake docx " + tag));
            var d = await Deliver("hoa@bluemail.test", $"""
                From: a@doitac.test
                To: hoa@bluemail.test
                Subject: office {tag}
                Message-ID: <{tag}@t>
                MIME-Version: 1.0
                Content-Type: multipart/mixed; boundary="b"

                --b
                Content-Type: text/plain; charset=utf-8

                báo cáo
                --b
                Content-Type: application/vnd.openxmlformats-officedocument.wordprocessingml.document; name="báo cáo.docx"
                Content-Disposition: attachment; filename*=utf-8''b%C3%A1o%20c%C3%A1o.docx
                Content-Transfer-Encoding: base64

                {docx}
                --b
                Content-Type: text/plain; name="note.txt"
                Content-Disposition: attachment; filename="note.txt"

                not office
                --b
                Content-Type: application/vnd.openxmlformats-officedocument.spreadsheetml.sheet; name="số liệu.xlsx"
                Content-Disposition: attachment; filename*=utf-8''s%E1%BB%91%20li%E1%BB%87u.xlsx
                Content-Transfer-Encoding: base64

                {docx}
                --b--
                """);
            using var api = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "hoa@bluemail.test", StackFixture.UserPassword));
            var thread = await Data(await api.GetAsync($"/api/v1/mail/threads/{d.ThreadId}"));
            var atts = thread.GetProperty("messages")[0].GetProperty("attachments").EnumerateArray().ToList();
            var report = atts.Single(a => a.GetProperty("fileName").GetString() == "báo cáo.docx");
            report.GetProperty("officeView").GetBoolean().Should().BeTrue();
            atts.Single(a => a.GetProperty("fileName").GetString() == "note.txt").GetProperty("officeView").GetBoolean().Should().BeFalse();
            (await api.PostAsJsonAsync($"/api/v1/mail/messages/{d.MessageId}/office-view", new { part = "3" })).StatusCode
                .Should().Be(HttpStatusCode.NotFound, "a text file has no view action");

            var view = await Data(await api.PostAsJsonAsync($"/api/v1/mail/messages/{d.MessageId}/office-view",
                new { part = report.GetProperty("partPath").GetString() }));
            var actionUrl = view.GetProperty("actionUrl").GetString()!;
            var token = view.GetProperty("accessToken").GetString()!;
            view.GetProperty("accessTokenTtl").GetInt64().Should().BeInRange(DateTimeOffset.UtcNow.AddMinutes(55).ToUnixTimeMilliseconds(),
                DateTimeOffset.UtcNow.AddMinutes(61).ToUnixTimeMilliseconds());
            actionUrl.Should().StartWith("https://office.test/edit?action=view&ui=").And.Contain("&WOPISrc=");
            actionUrl.Should().Contain("&rs=").And.NotContain("<").And.NotContain("hid=", "placeholders BlueMail does not fill are dropped");
            var wopiSrc = Uri.UnescapeDataString(actionUrl[(actionUrl.IndexOf("WOPISrc=", StringComparison.Ordinal) + 8)..]);
            wopiSrc.Should().StartWith(StackFixture.WebUrl + "/api/v1/wopi/files/");
            var filePath = new Uri(wopiSrc).AbsolutePath;
            var fileId = filePath[(filePath.LastIndexOf('/') + 1)..];

            // The token: ES256, verified with BlueMail's JWKS the way BlueOffice does; claims as agreed.
            using var anon = stack.Api.CreateClient();
            var jwks = JsonDocument.Parse(await anon.GetStringAsync("/api/v1/wopi/jwks")).RootElement.GetProperty("keys")[0];
            using (var ec = ECDsa.Create(new ECParameters
                   {
                       Curve = ECCurve.NamedCurves.nistP256,
                       Q = new ECPoint { X = Base64Url.DecodeFromChars(jwks.GetProperty("x").GetString()), Y = Base64Url.DecodeFromChars(jwks.GetProperty("y").GetString()) },
                   }))
            {
                var parts = token.Split('.');
                ec.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256).Should().BeTrue();
                var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0])).RootElement;
                header.GetProperty("kid").GetString().Should().Be(jwks.GetProperty("kid").GetString());
                var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1])).RootElement;
                (claims.GetProperty("iss").GetString(), claims.GetProperty("aud").GetString(), claims.GetProperty("fid").GetString())
                    .Should().Be((StackFixture.WebUrl, "blueoffice", fileId));
                var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "hoa@bluemail.test").Select(u => u.TenantId).SingleAsync());
                claims.GetProperty("tid").GetString().Should().Be(tenant.ToString("D"));
                claims.GetProperty("sub").GetString().Should().NotBeNullOrEmpty();
                claims.GetProperty("name").GetString().Should().NotBeNullOrEmpty();
            }

            // CheckFileInfo and GetFile, proven by BlueOffice's key.
            var info = await anon.SendAsync(Wopi(filePath, token, proofKey));
            var infoBody = await info.Content.ReadAsStringAsync();
            info.StatusCode.Should().Be(HttpStatusCode.OK, infoBody);
            var fileInfo = JsonDocument.Parse(infoBody).RootElement;
            (fileInfo.GetProperty("BaseFileName").GetString(), fileInfo.GetProperty("Size").GetInt64(), fileInfo.GetProperty("ReadOnly").GetBoolean(),
                fileInfo.GetProperty("UserCanWrite").GetBoolean()).Should().Be(("báo cáo.docx", 13 + tag.Length, true, false));
            var contents = await anon.SendAsync(Wopi(filePath + "/contents", token, proofKey));
            contents.StatusCode.Should().Be(HttpStatusCode.OK);
            (await contents.Content.ReadAsStringAsync()).Should().Be("PK fake docx " + tag);

            // Refused: no proof, a proof by another key, an old proof, a token for another file, a forged token, no token.
            (await anon.SendAsync(Wopi(filePath, token, proofKey, proof: false))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            using (var other = RSA.Create(2048))
            {
                (await anon.SendAsync(Wopi(filePath, token, other))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }

            (await anon.SendAsync(Wopi(filePath, token, proofKey, DateTime.UtcNow.AddMinutes(-25)))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            var sheet = atts.Single(a => a.GetProperty("fileName").GetString() == "số liệu.xlsx");
            var sheetView = await Data(await api.PostAsJsonAsync($"/api/v1/mail/messages/{d.MessageId}/office-view", new { part = sheet.GetProperty("partPath").GetString() }));
            var sheetSrc = Uri.UnescapeDataString(sheetView.GetProperty("actionUrl").GetString()!.Split("WOPISrc=")[1]);
            var sheetPath = new Uri(sheetSrc).AbsolutePath;
            sheetPath.Should().NotBe(filePath);
            (await anon.SendAsync(Wopi(sheetPath, sheetView.GetProperty("accessToken").GetString()!, proofKey))).StatusCode.Should().Be(HttpStatusCode.OK);
            (await anon.SendAsync(Wopi(sheetPath, token, proofKey))).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the token names one file");
            (await anon.SendAsync(Wopi(filePath[..(filePath.LastIndexOf('/') + 1)] + "x" + fileId[1..], token, proofKey))).StatusCode
                .Should().Be(HttpStatusCode.Unauthorized, "a changed file id fails its signature");
            var forged = token[..token.LastIndexOf('.')] + ".AAAA";
            (await anon.SendAsync(Wopi(filePath, forged, proofKey))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await anon.GetAsync(filePath)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // BUG-218: whoever holds the token can post it to BlueOffice; it ends with the sign-in it was made in.
            var stamp = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "hoa@bluemail.test").Select(u => u.SecurityStamp).SingleAsync());
            try
            {
                await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "hoa@bluemail.test").ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "changed")));
                (await anon.SendAsync(Wopi(filePath, token, proofKey))).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "every session of the person was ended");
            }
            finally
            {
                await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "hoa@bluemail.test").ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, stamp)));
            }

            (await anon.SendAsync(Wopi(filePath, token, proofKey))).StatusCode.Should().Be(HttpStatusCode.OK, "the same sign-in again");

            // Someone else cannot start a view of this message.
            using var stranger = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "kenji@bluemail.test", StackFixture.UserPassword));
            (await stranger.PostAsJsonAsync($"/api/v1/mail/messages/{d.MessageId}/office-view", new { part = report.GetProperty("partPath").GetString() }))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            discovery.Handler = null;
        }
    }

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> f)
    {
        await using var scope = stack.ApiScope();
        return await f(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }
}
