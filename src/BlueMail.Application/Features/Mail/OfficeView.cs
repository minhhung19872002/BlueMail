using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using BlueMail.Application.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Mail;

/// <summary>
/// Viewing Office attachments in BlueOffice (docs/16 section 4): BlueMail is a read-only WOPI host. The reading pane posts
/// <see cref="OfficeViewDto"/> into an iframe of BlueOffice, which calls back CheckFileInfo and GetFile with a JWT BlueMail
/// signed (<see cref="ProductTokens"/>, checked by Office through BlueMail's JWKS). Every WOPI call is checked: token, proof
/// key of BlueOffice, and the person's access to the mailbox again.
/// </summary>
public static class OfficeFiles
{
    public const string Audience = "blueoffice";
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(1);

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".docm", ".dotx", ".doc", ".odt", ".xlsx", ".xlsm", ".xltx", ".xls", ".ods", ".pptx", ".pptm", ".potx", ".ppsx", ".ppt", ".odp",
    };

    /// <summary>An attachment BlueOffice can show (the discovery decides in the end).</summary>
    public static bool IsOfficeFile(string? fileName) => fileName is not null && Extensions.Contains(Path.GetExtension(fileName));

    /// <summary>The path BlueOffice calls (WOPISrc = base + file id); behind the same proxy as the rest of the API.</summary>
    public static string WopiBase(BmSettings settings) => settings.WebUrl + "/api/v1/wopi/files/";
}

/// <summary>A WOPI file id: which part of which message, for whom; HMAC-signed so it cannot be pointed elsewhere.</summary>
public sealed class WopiFileIds(KeyService keys)
{
    private readonly byte[] _key = keys.DeriveKey("wopi-file-id");

    public sealed record FileRef(Guid TenantId, Guid UserId, Guid MailboxId, Guid MessageId, string Part);

    public string Encode(FileRef f)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(f);
        return Base64Url.EncodeToString(payload) + "." + Base64Url.EncodeToString(HMACSHA256.HashData(_key, payload).AsSpan(0, 16));
    }

    public FileRef? Decode(string id)
    {
        var dot = id.IndexOf('.');
        if (dot <= 0 || id.Length > 1024)
        {
            return null;
        }

        try
        {
            var payload = Base64Url.DecodeFromChars(id.AsSpan(0, dot));
            return CryptographicOperations.FixedTimeEquals(Base64Url.DecodeFromChars(id.AsSpan(dot + 1)), HMACSHA256.HashData(_key, payload).AsSpan(0, 16))
                ? JsonSerializer.Deserialize<FileRef>(payload)
                : null;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>BlueOffice's WOPI discovery (view actions by extension, proof keys), read from BM_OFFICE_URL and kept an hour.</summary>
public sealed class OfficeDiscovery(BmSettings settings, ILogger<OfficeDiscovery> log) : IDisposable
{
    /// <summary>Tests replace the network.</summary>
    public HttpMessageHandler? Handler { get; set; }

    public sealed record Discovery(IReadOnlyDictionary<string, string> ViewUrls, IReadOnlyList<RSAParameters> ProofKeys, DateTimeOffset ReadAt);

    private Discovery? _cached;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Dispose() => _gate.Dispose();

    public async Task<Discovery?> GetAsync(bool refresh, CancellationToken ct)
    {
        if (settings.OfficeUrl is null)
        {
            return null;
        }

        var current = _cached;
        if (!refresh && current is not null && current.ReadAt > DateTimeOffset.UtcNow.AddHours(-1))
        {
            return current;
        }

        await _gate.WaitAsync(ct);
        try
        {
            using var http = Handler is null ? new HttpClient() : new HttpClient(Handler, disposeHandler: false);
            http.Timeout = TimeSpan.FromSeconds(15);
            var xml = await http.GetStringAsync(settings.OfficeUrl + "/hosting/discovery", ct);
            return _cached = Parse(xml);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            log.LogWarning("BlueOffice discovery unavailable: {Error}", e.Message);
            return current;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static Discovery Parse(string xml)
    {
        var doc = XDocument.Parse(xml);
        var views = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in doc.Descendants().Where(e => e.Name.LocalName == "action" && (string?)e.Attribute("name") == "view"))
        {
            if ((string?)a.Attribute("ext") is { Length: > 0 } ext && (string?)a.Attribute("urlsrc") is { Length: > 0 } url)
            {
                views.TryAdd("." + ext.TrimStart('.'), url);
            }
        }

        var keys = new List<RSAParameters>();
        if (doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "proof-key") is { } pk)
        {
            foreach (var (m, e) in new[] { ("modulus", "exponent"), ("oldmodulus", "oldexponent") })
            {
                if ((string?)pk.Attribute(m) is { Length: > 0 } mod && (string?)pk.Attribute(e) is { Length: > 0 } exp)
                {
                    keys.Add(new RSAParameters { Modulus = Convert.FromBase64String(mod), Exponent = Convert.FromBase64String(exp) });
                }
            }
        }

        return new Discovery(views, keys, DateTimeOffset.UtcNow);
    }

    /// <summary>The action URL: optional &lt;name=VALUE&amp;&gt; parts filled (UI language) or dropped, then WOPISrc.</summary>
    public static string ActionUrl(string urlsrc, string wopiSrc, string? uiLanguage)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < urlsrc.Length)
        {
            var open = urlsrc.IndexOf('<', i);
            if (open < 0)
            {
                sb.Append(urlsrc, i, urlsrc.Length - i);
                break;
            }

            sb.Append(urlsrc, i, open - i);
            var close = urlsrc.IndexOf('>', open);
            if (close < 0)
            {
                break;
            }

            var part = urlsrc[(open + 1)..close]; // "ui=UI_LLCC&"
            var eq = part.IndexOf('=');
            if (eq > 0 && part[(eq + 1)..].TrimEnd('&') is "UI_LLCC" or "DC_LLCC" && uiLanguage is not null)
            {
                sb.Append(part[..(eq + 1)]).Append(Uri.EscapeDataString(uiLanguage)).Append('&');
            }

            i = close + 1;
        }

        var s = sb.ToString();
        var sep = s.EndsWith('?') || s.EndsWith('&') ? "" : s.Contains('?') ? "&" : "?";
        return s + sep + "WOPISrc=" + Uri.EscapeDataString(wopiSrc);
    }
}

/// <summary>WOPI proof keys (X-WOPI-Proof): BlueOffice signs each call with its discovery key.</summary>
public static class WopiProof
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(20);

    /// <summary>The bytes signed: lengths (big-endian int32) and values of the token, the upper-case URL and the timestamp.</summary>
    public static byte[] Expected(string accessToken, string url, long timestamp)
    {
        var token = Encoding.UTF8.GetBytes(accessToken);
        var u = Encoding.UTF8.GetBytes(url.ToUpperInvariant());
        var buffer = new byte[4 + token.Length + 4 + u.Length + 4 + 8];
        var span = buffer.AsSpan();
        BinaryPrimitives.WriteInt32BigEndian(span, token.Length);
        token.CopyTo(span[4..]);
        var at = 4 + token.Length;
        BinaryPrimitives.WriteInt32BigEndian(span[at..], u.Length);
        u.CopyTo(span[(at + 4)..]);
        at += 4 + u.Length;
        BinaryPrimitives.WriteInt32BigEndian(span[at..], 8);
        BinaryPrimitives.WriteInt64BigEndian(span[(at + 4)..], timestamp);
        return buffer;
    }

    /// <summary>
    /// Valid when the proof (or the old proof) verifies with the current or the old key, as WOPI prescribes, and the timestamp
    /// (.NET ticks, UTC) is at most 20 minutes old.
    /// </summary>
    public static bool Verify(IReadOnlyList<RSAParameters> keys, string accessToken, string url, string? timestamp, string? proof, string? proofOld, DateTimeOffset now)
    {
        if (!long.TryParse(timestamp, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ticks)
            || ticks <= 0 || ticks > DateTime.MaxValue.Ticks || now.UtcDateTime - new DateTime(ticks, DateTimeKind.Utc) > MaxAge || keys.Count == 0)
        {
            return false;
        }

        var data = Expected(accessToken, url, ticks);
        bool Check(RSAParameters key, string? signature)
        {
            if (string.IsNullOrEmpty(signature))
            {
                return false;
            }

            try
            {
                using var rsa = RSA.Create();
                rsa.ImportParameters(key);
                return rsa.VerifyData(data, Convert.FromBase64String(signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            catch (Exception e) when (e is FormatException or CryptographicException)
            {
                return false;
            }
        }

        // keys[0] = current, keys[1] = old (when given).
        return Check(keys[0], proof) || Check(keys[0], proofOld) || (keys.Count > 1 && Check(keys[1], proof));
    }
}

public sealed record OfficeViewDto(string ActionUrl, string AccessToken, long AccessTokenTtl);

/// <summary>Opens an Office attachment in BlueOffice: the action URL and the token the reading pane posts into the iframe.</summary>
public sealed record StartOfficeViewCommand(Guid? MailboxId, Guid MessageId, string Part) : IRequest<OfficeViewDto>;

public sealed class StartOfficeViewHandler(MailboxOpener opener, PgMailStore store, OfficeDiscovery discovery, WopiFileIds ids, ProductTokens tokens,
    BmSettings settings, BlueMailDbContext db, ICurrentUser me) : IRequestHandler<StartOfficeViewCommand, OfficeViewDto>
{
    public async Task<OfficeViewDto> Handle(StartOfficeViewCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        var message = await store.GetMessageAsync(access, c.MessageId, ct) ?? throw AppException.NotFound("message_not_found");
        var attachment = message.Attachments.FirstOrDefault(a => a.PartPath == c.Part) ?? throw AppException.NotFound("attachment_not_found");
        if (attachment.VirusStatus == VirusStatus.Infected)
        {
            throw AppException.Forbidden("attachment_infected");
        }

        var ext = Path.GetExtension(attachment.FileName ?? "");
        var d = await discovery.GetAsync(refresh: false, ct);
        if (d is null || !OfficeFiles.IsOfficeFile(attachment.FileName) || !d.ViewUrls.TryGetValue(ext, out var urlsrc))
        {
            throw AppException.NotFound("office_view_unavailable");
        }

        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == access.ActorUserId)
            .Select(u => new { u.BlueIdSub, u.DisplayName, u.PrimaryEmail, u.Locale, u.SecurityStamp }).FirstAsync(ct);
        var fileId = ids.Encode(new WopiFileIds.FileRef(access.TenantId, access.ActorUserId, access.MailboxId, message.Id, attachment.PartPath));
        var exp = DateTimeOffset.UtcNow.Add(OfficeFiles.TokenLifetime);
        var token = tokens.Sign(new JsonObject
        {
            ["iss"] = settings.WebUrl,
            ["aud"] = OfficeFiles.Audience,
            ["sub"] = user.BlueIdSub ?? access.ActorUserId.ToString("D"),
            ["name"] = string.IsNullOrWhiteSpace(user.DisplayName) ? user.PrimaryEmail : user.DisplayName,
            ["tid"] = access.TenantId.ToString("D"),
            ["fid"] = fileId,
            ["exp"] = exp.ToUnixTimeSeconds(),
            // The token ends with this sign-in, like the content links (BUG-218): it can be posted to BlueOffice by whoever holds it.
            ["bm_sid"] = me.SessionId.ToString("D"),
            ["bm_stamp"] = user.SecurityStamp is { } current ? BlueMail.Infrastructure.Security.SignedUrls.StampTag(current) : null,
        });
        var ui = (user.Locale ?? "en").StartsWith("vi", StringComparison.OrdinalIgnoreCase) ? "vi-VN" : "en-US";
        return new OfficeViewDto(OfficeDiscovery.ActionUrl(urlsrc, OfficeFiles.WopiBase(settings) + fileId, ui), token, exp.ToUnixTimeMilliseconds());
    }
}

/// <summary>A file for BlueOffice: <see cref="Content"/> is a temporary file the caller disposes (BUG-286).</summary>
public sealed record WopiFile(string FileName, Stream Content, string Version, string OwnerId, string UserId, string UserName);

/// <summary>The two WOPI calls of a read-only host. Anything wrong answers 401 (WOPI: invalid token) or 404.</summary>
public sealed class WopiHost(WopiFileIds ids, ProductTokens tokens, OfficeDiscovery discovery, IMailStore stores, PgMailStore store, ILogger<WopiHost> log,
    BlueMailDbContext db, BlueId.BlueIdMailRevocations marks)
{
    public sealed class WopiUnauthorizedException : Exception;

    public async Task<WopiFile> ReadAsync(string fileId, string accessToken, string requestUrl, string? timestamp, string? proof, string? proofOld, CancellationToken ct)
    {
        var claims = tokens.Verify(accessToken, OfficeFiles.Audience);
        var file = ids.Decode(fileId);
        if (claims is null || file is null || claims["fid"]?.GetValue<string>() != fileId
            || !Guid.TryParse(claims["bm_sid"]?.GetValue<string>(), out var session)
            || !await SignedContent.StillSignedInAsync(db, marks, file.TenantId, file.UserId, session, claims["bm_stamp"]?.GetValue<string>(), ct))
        {
            throw new WopiUnauthorizedException();
        }

        var d = await discovery.GetAsync(refresh: false, ct);
        var now = DateTimeOffset.UtcNow;
        if (d is null || !WopiProof.Verify(d.ProofKeys, accessToken, requestUrl, timestamp, proof, proofOld, now))
        {
            // BlueOffice may have rotated its key since we read the discovery: read it again once.
            d = await discovery.GetAsync(refresh: true, ct);
            if (d is null || !WopiProof.Verify(d.ProofKeys, accessToken, requestUrl, timestamp, proof, proofOld, now))
            {
                log.LogWarning("WOPI call with a bad or missing proof refused");
                throw new WopiUnauthorizedException();
            }
        }

        MailboxAccess access;
        try
        {
            access = await stores.OpenAsync(file.TenantId, file.UserId, file.MailboxId, ct); // access may have been taken back since
        }
        catch (MailboxAccessDeniedException)
        {
            throw new WopiUnauthorizedException();
        }

        // Every CheckFileInfo and GetFile decoded the whole file into memory, the first only for its size (BUG-286).
        var part = await store.OpenPartAsync(access, file.MessageId, file.Part, ct) ?? throw AppException.NotFound("attachment_not_found");
        if (part.Info.VirusStatus == VirusStatus.Infected)
        {
            await part.Content.DisposeAsync();
            throw AppException.NotFound("attachment_not_found");
        }

        return new WopiFile(SignedContent.SafeFileName(part.Info.FileName ?? "attachment"), part.Content, file.MessageId.ToString("N") + ":" + file.Part,
            file.MailboxId.ToString("D"), claims["sub"]?.GetValue<string>() ?? "", claims["name"]?.GetValue<string>() ?? "");
    }

    /// <summary>CheckFileInfo of a read-only file (WOPI names, PascalCase).</summary>
    public static object CheckFileInfo(WopiFile f) => new Dictionary<string, object>
    {
        ["BaseFileName"] = f.FileName,
        ["Size"] = f.Content.Length,
        ["OwnerId"] = f.OwnerId,
        ["UserId"] = f.UserId,
        ["UserFriendlyName"] = f.UserName,
        ["Version"] = f.Version,
        ["ReadOnly"] = true,
        ["UserCanWrite"] = false,
        ["SupportsUpdate"] = false,
        ["SupportsLocks"] = false,
        ["DisablePrint"] = false,
        ["DisableExport"] = false,
    };
}
