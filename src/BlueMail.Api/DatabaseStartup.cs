using BlueMail.Application.Seeding;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Api;

/// <summary>
/// What the API does once at start (docs/13 B7, formerly the embedded identity host): migrate the database (EF's migration lock
/// makes concurrent API/worker starts safe; BM_DB_MIGRATE=false skips it), make BlueMail's platform tenant, and — for tests only
/// until docs/13 B6 — seed the sample data (BM_SEED_SAMPLE_DATA=true).
/// </summary>
internal static class DatabaseStartup
{
    public static async Task RunAsync(IServiceProvider services, IConfiguration config, BmSettings settings)
    {
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("startup");
        var db = sp.GetRequiredService<BlueMailDbContext>();
        if (!string.Equals(config["BM_DB_MIGRATE"], "false", StringComparison.OrdinalIgnoreCase))
        {
            // Index builds on a large messages table take minutes, not the default 30 s (BUG-072).
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(int.TryParse(config["BM_DB_MIGRATE_TIMEOUT_MINUTES"], out var m) ? m : 60));
            await db.Database.MigrateAsync();
            db.Database.SetCommandTimeout(null);
        }

        // Data Protection keys stored before they were sealed with the master key go (BUG-239): people sign in again once.
        if (await BlueMail.Infrastructure.Security.DataProtectionAtRest.DropUnsealedKeysAsync(db, CancellationToken.None) is > 0 and var dropped)
        {
            log.LogWarning("Removed {Count} Data Protection key(s) stored unsealed; open web sessions must sign in again", dropped);
        }

        var seeder = sp.GetRequiredService<SampleDataSeeder>();
        // The platform tenant's own domain. BM_PLATFORM_DOMAIN also names the mail host names (smtp./imap./mta-sts.), whose domain is
        // often a customer's mail domain too (docs/14: users at @mail.bluestar.com.vn): then the tenant needs another one, as domains
        // are unique in BlueMail.
        var platformDomain = config["BM_PLATFORM_TENANT_DOMAIN"] is { Length: > 0 } own ? own
            : config["BM_PLATFORM_DOMAIN"] ?? settings.MailHostname[(settings.MailHostname.IndexOf('.', StringComparison.Ordinal) + 1)..];
        await seeder.EnsurePlatformTenantAsync(platformDomain, CancellationToken.None);

        if (!string.Equals(config["BM_SEED_SAMPLE_DATA"], "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        log.LogWarning("BM_SEED_SAMPLE_DATA=true: seeding the sample tenants (tests only, docs/13 B6)");
        var options = new SeedOptions(config["BM_PLATFORM_ADMIN_EMAIL"] ?? "", config["BM_PLATFORM_ADMIN_PASSWORD"] ?? "", platformDomain,
            config["BM_SEED_USER_PASSWORD"], config["BM_DEV_DKIM_DIR"]);
        if (options.PlatformAdminEmail.Length > 0 && options.PlatformAdminPassword.Length > 0)
        {
            await seeder.SeedPlatformAsync(options, CancellationToken.None);
        }

        await seeder.SeedSampleTenantsAsync(options, CancellationToken.None);
    }
}
