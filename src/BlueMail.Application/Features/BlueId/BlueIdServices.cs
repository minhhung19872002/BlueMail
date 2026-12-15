using BlueID.AspNetCore;
using BlueMail.Infrastructure.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace BlueMail.Application.Features.BlueId;

/// <summary>The BlueID client for every BlueMail process that needs it (API, IMAP, SMTP submission): docs/13 3.3.</summary>
public static class BlueIdServices
{
    public static IServiceCollection AddBlueMailBlueId(this IServiceCollection services, BlueIdSettings blueId)
    {
        services.AddSingleton(blueId);
        services.AddBlueId(o =>
        {
            o.Issuer = blueId.Issuer;
            o.Resource = blueId.Resource;
            o.ClientId = blueId.ClientId;
            o.KeyId = blueId.KeyId;
            o.PrivateKeyPem = blueId.PrivateKeyPem;
            o.EventBearerToken = blueId.EventBearerToken;
            o.BackchannelHandler = BlueIdHttp.CreateHandler(blueId);
        });
        services.AddMemoryCache();
        services.AddSingleton<BlueIdMailRevocations>();
        // The mirror gives a domain that arrives its DKIM key (BUG-123); IMAP has no sending core, so bring it here (BUG-131).
        services.TryAddScoped<Sending.DkimKeyService>();
        services.AddScoped<BlueIdDirectoryMirror>();
        services.AddScoped<BlueIdDirectorySync>();
        services.AddScoped<BlueMail.MailStore.IAddressDirectory, BlueIdAddressDirectory>(); // MX and internal delivery (docs/13 3.5)
        services.AddScoped<IExternalLegalHold, BlueIdLegalHolds>();
        return services;
    }
}

/// <summary>
/// What open IMAP/SMTP connections check besides the security stamp (contract 7.5): app passwords and BlueID sessions that were
/// revoked one by one. The API process receives the events; the mail-program processes read the marks from Valkey.
/// </summary>
public sealed class BlueIdMailRevocations(IConnectionMultiplexer? valkey = null)
{
    /// <summary>Longer than any mail connection lasts; a new sign-in with a revoked app password is refused by BlueID itself.</summary>
    public static readonly TimeSpan AppPasswordMark = TimeSpan.FromDays(30);

    /// <summary>Contract 7.5: at least the longest access token lifetime (60 minutes); here longer than a signed content link lives (BUG-218).</summary>
    public static readonly TimeSpan SessionMark = BlueMail.Infrastructure.Security.SignedUrls.Lifetime + TimeSpan.FromMinutes(10);

    private static RedisKey AppKey(Guid id) => "bm:bid:app-revoked:" + id.ToString("N");

    private static RedisKey SidKey(Guid id) => "bm:bid:sid-revoked:" + id.ToString("N");

    public Task RevokeAppPasswordAsync(Guid id) => valkey?.GetDatabase().StringSetAsync(AppKey(id), "1", AppPasswordMark) ?? Task.CompletedTask;

    public async Task RevokeSessionsAsync(IEnumerable<Guid> ids)
    {
        if (valkey is null)
        {
            return;
        }

        foreach (var id in ids)
        {
            await valkey.GetDatabase().StringSetAsync(SidKey(id), "1", SessionMark);
        }
    }

    public async Task<bool> IsAppPasswordRevokedAsync(Guid id) => valkey is not null && await valkey.GetDatabase().KeyExistsAsync(AppKey(id));

    public async Task<bool> IsSessionRevokedAsync(Guid id) => valkey is not null && await valkey.GetDatabase().KeyExistsAsync(SidKey(id));
}
