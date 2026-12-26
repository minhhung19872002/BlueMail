using System.Security.Cryptography;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace BlueMail.IntegrationTests.Infrastructure;

/// <summary>
/// Real PostgreSQL 16 and Valkey in containers, BlueID and the API hosted in-process against them.
/// BlueID's start-up migrates the database and seeds the platform admin and the two sample tenants.
/// </summary>
public sealed class StackFixture : IAsyncLifetime
{
    public const string WebUrl = "http://web.test";
    public const string PlatformAdmin = "admin@platform.test";
    public const string PlatformAdminPassword = "Platform-Admin-2026!";
    public const string UserPassword = "Sample-User-2026!";

    /// <summary>
    /// A free loopback port for the IMAP source an import test runs itself: chosen at start, not fixed, because Windows reserves
    /// ranges of ports after a restart (winnat, `netsh interface ipv4 show excludedportrange`) and a fixed one may fall inside.
    /// </summary>
    public static int ImapSourcePort { get; } = FreeLoopbackPort();

    private static int FreeLoopbackPort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:16.16-alpine")
        .WithDatabase("bluemail")
        .WithUsername("bluemail")
        .WithPassword("bluemail-test")
        .Build();

    private readonly IContainer _valkey = new ContainerBuilder("valkey/valkey:8.1.12-alpine3.24")
        .WithPortBinding(6379, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"))
        .Build();

    // Garage, the S3 server of the deployment (deploy/garage), configured like scripts/s3-init.sh.
    public const string S3AccessKey = "GK" + "00112233445566778899aabb";
    public const string S3SecretKey = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private readonly IContainer _s3 = new ContainerBuilder("dxflrs/garage:v2.5.0")
        .WithResourceMapping(File.ReadAllBytes(Path.Combine(RepoRoot(), "deploy", "garage", "garage.toml")), DotNet.Testcontainers.Builders.FilePath.Of("/etc/garage.toml"))
        .WithEnvironment("GARAGE_RPC_SECRET", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)))
        .WithEnvironment("GARAGE_ADMIN_TOKEN", "test-admin")
        .WithPortBinding(3900, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("S3 API server listening")) // image has no shell for port probes
        .Build();

    public WebApplicationFactory<BlueMail.Api.ApiAssemblyMarker> Api { get; private set; } = null!;
    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_pg.StartAsync(), _valkey.StartAsync(), _s3.StartAsync());
        await InitGarageAsync();
        ConnectionString = _pg.GetConnectionString() + ";Include Error Detail=true";
        await using (var conn = new NpgsqlConnection(ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS unaccent; CREATE EXTENSION IF NOT EXISTS pg_trgm; CREATE EXTENSION IF NOT EXISTS pgcrypto;", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        var env = new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Testing",
            ["BM_DB_CONNECTION"] = ConnectionString,
            ["BM_MASTER_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["BM_VALKEY"] = $"{_valkey.Hostname}:{_valkey.GetMappedPublicPort(6379)}",
            ["BM_S3_ENDPOINT"] = $"http://{_s3.Hostname}:{_s3.GetMappedPublicPort(3900)}",
            ["BM_S3_ACCESS_KEY"] = S3AccessKey,
            ["BM_S3_SECRET_KEY"] = S3SecretKey,
            ["BM_WEB_URL"] = WebUrl,
            ["BM_MAIL_HOSTNAME"] = "mx.bluemail.test",
            ["BM_OFFICE_URL"] = "https://office.test",
            ["BM_DRIVE_API_URL"] = "https://drive.test/api/v1",
            ["BM_DRIVE_RESOURCE"] = "https://api.drive.test",
            ["BM_BLUEADMIN_URL"] = "https://admin.test",
            ["BM_BLUEADMIN_RESOURCE"] = "https://api.admin.test",
            ["BM_PSL_URL"] = "off", // tests never download; PublicSuffixFeedTests drive the feed directly
            // Every test reaches the API from the same in-process "client IP": the per-IP limit (600/min in production) would
            // throttle the suite itself once it has enough tests. No test exercises that limit.
            ["BM_API_RATE_PER_MINUTE"] = "100000",
            ["BM_EF_STRICT"] = "true",
            ["BM_LOG_DIR"] = Path.Combine(Path.GetTempPath(), "bluemail-tests-" + Guid.NewGuid().ToString("N")),
            ["BM_PLATFORM_ADMIN_EMAIL"] = PlatformAdmin,
            ["BM_PLATFORM_ADMIN_PASSWORD"] = PlatformAdminPassword,
            ["BM_PLATFORM_DOMAIN"] = "platform.test",
            ["BM_SEED_SAMPLE_DATA"] = "true",
            ["BM_SEED_USER_PASSWORD"] = UserPassword,
            ["BM_DNS_SERVERS"] = "127.0.0.1:9", // nothing answers: the domain wizard uses FakeDomainDns below
            // Import tests read the dev Dovecot of doitac.test (deploy/docker-compose.dev.yml, 127.0.0.1:55993).
            ["BM_IMPORT_ALLOW_PRIVATE"] = "true",
            ["BM_IMPORT_PORTS"] = $"993,{DoitacImapPort},{ImapSourcePort}",
            ["BM_IMPORT_TRUSTED_CERTS"] = Path.Combine(RepoRoot(), "deploy", "dev", "postfix", "tls", "cert.pem"),
        };
        foreach (var (k, v) in env)
        {
            Environment.SetEnvironmentVariable(k, v);
        }

        Api = BlueIdApi; // migrates and seeds the sample people at start (until docs/13 B6); tokens come from the test BlueID
    }

    public async Task DisposeAsync()
    {
        if (_blueIdApi is not null)
        {
            await _blueIdApi.DisposeAsync();
        }

        if (_blueId is not null)
        {
            await _blueId.DisposeAsync();
        }

        if (_blueIdClientKey is not null)
        {
            File.Delete(_blueIdClientKey);
        }
        await _pg.DisposeAsync();
        await _valkey.DisposeAsync();
        await _s3.DisposeAsync();
    }

    private async Task InitGarageAsync()
    {
        async Task<string> Garage(params string[] args)
        {
            var r = await _s3.ExecAsync(["/garage", .. args]);
            if (r.ExitCode != 0)
            {
                throw new InvalidOperationException($"garage {string.Join(' ', args)}: {r.Stderr}");
            }

            return r.Stdout;
        }

        string status = "";
        for (var i = 0; i < 30; i++)
        {
            var r = await _s3.ExecAsync(["/garage", "status"]);
            if (r.ExitCode == 0 && System.Text.RegularExpressions.Regex.IsMatch(r.Stdout, "(?m)^[0-9a-f]{16}"))
            {
                status = r.Stdout;
                break;
            }

            await Task.Delay(500);
        }

        var node = System.Text.RegularExpressions.Regex.Match(status, "(?m)^([0-9a-f]{16})").Groups[1].Value;
        await Garage("layout", "assign", "-z", "dc1", "-c", "1G", node);
        await Garage("layout", "apply", "--version", "1");
        await Garage("key", "import", "--yes", "-n", "bluemail", S3AccessKey, S3SecretKey);
        foreach (var bucket in new[] { "bm-messages", "bm-attachments-large", "bm-exports", "bm-backups" })
        {
            await Garage("bucket", "create", bucket);
            await Garage("bucket", "allow", "--read", "--write", "--owner", bucket, "--key", S3AccessKey);
        }
    }

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BlueMail.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    /// <summary>Every write to one mailbox fails until the result is disposed (a database problem that touches one mailbox only).</summary>
    public Task<IAsyncDisposable> RefuseWritesAsync(Guid mailbox) => OnWriteAsync(mailbox, "RAISE EXCEPTION 'refused';");

    /// <summary>Every write to one mailbox runs <paramref name="body"/> (PL/pgSQL) first, until the result is disposed.</summary>
    public async Task<IAsyncDisposable> OnWriteAsync(Guid mailbox, string body)
    {
        var name = "refuse_" + Guid.NewGuid().ToString("N")[..12];
        await SqlAsync($$"""
            CREATE FUNCTION mail.{{name}}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN {{body}} RETURN NEW; END $f$;
            CREATE TRIGGER {{name}} BEFORE UPDATE ON mail.mailboxes FOR EACH ROW WHEN (NEW.id = '{{mailbox}}') EXECUTE FUNCTION mail.{{name}}();
            """);
        return new Undo(() => SqlAsync($"DROP TRIGGER {name} ON mail.mailboxes; DROP FUNCTION mail.{name}();"));
    }

    public async Task SqlAsync(string sql)
    {
        await using var c = new Npgsql.NpgsqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, c);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class Undo(Func<Task> undo) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await undo();
    }

    public AsyncServiceScope ApiScope() => Api.Services.CreateAsyncScope();

    /// <summary>The dev Dovecot of doitac.test on the host: 55993, or BM_TEST_DOITAC_IMAP_PORT where Windows reserves that port.</summary>
    public static int DoitacImapPort { get; } =
        int.TryParse(Environment.GetEnvironmentVariable("BM_TEST_DOITAC_IMAP_PORT"), out var p) ? p : 55993;

    private FakeBlueId? _blueId;
    private WebApplicationFactory<BlueMail.Api.ApiAssemblyMarker>? _blueIdApi;
    private string? _blueIdClientKey;

    /// <summary>The test-only BlueID (docs/13 3.8).</summary>
    /// <remarks>Made under a lock: two first callers at once (a host starting, a test) made two fakes with two signing keys, and
    /// sign-in then failed now and then with a signature error.</remarks>
    public FakeBlueId BlueId
    {
        get
        {
            lock (_blueIdGate)
            {
                return _blueId ??= new FakeBlueId();
            }
        }
    }

    private readonly object _blueIdGate = new();

    /// <summary>The API in BM_IDENTITY=blueid mode against <see cref="BlueId"/>, same database and stores as <see cref="Api"/>.</summary>
    public WebApplicationFactory<BlueMail.Api.ApiAssemblyMarker> BlueIdApi
    {
        get
        {
            lock (_blueIdGate)
            {
                return _blueIdApi ?? StartBlueIdApi();
            }
        }
    }

    private WebApplicationFactory<BlueMail.Api.ApiAssemblyMarker> StartBlueIdApi()
    {
        {
            _blueIdClientKey = FakeBlueId.WriteClientKey();
            var fake = BlueId;
            _blueIdApi = new WebApplicationFactory<BlueMail.Api.ApiAssemblyMarker>().WithWebHostBuilder(b => b.UseEnvironment("Testing")
                .UseSetting("BM_BLUEID_ISSUER", FakeBlueId.Issuer)
                .UseSetting("BM_BLUEID_RESOURCE", FakeBlueId.MailResource)
                .UseSetting("BM_BLUEID_MAIL_SENDERS", "NoReply@blueid-mail.test")
                .UseSetting("BM_BLUEID_KEY_FILE", _blueIdClientKey)
                .ConfigureServices(s =>
                {
                    s.AddSingleton<BlueMail.Application.Features.Admin.Domains.IDomainDns>(Dns);
                    // As BlueID's sample does in its tests: reach the test BlueID through its in-memory handler.
                    s.PostConfigure<BlueID.AspNetCore.BlueIdOptions>(o => o.BackchannelHandler = fake.Handler);
                }));
            _ = _blueIdApi.Server;
            return _blueIdApi;
        }
    }

    /// <summary>BlueID delivers a security event (contract 7.1); the API must accept it.</summary>
    public async Task PushBlueIdEventAsync(string set)
    {
        using var c = BlueIdApi.CreateClient();
        using var body = new StringContent(set, System.Text.Encoding.ASCII);
        body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/secevent+jwt");
        var r = await c.PostAsync("/blueid/events", body);
        if (r.StatusCode != System.Net.HttpStatusCode.Accepted)
        {
            throw new InvalidOperationException($"BlueID event refused: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        }
    }

    /// <summary>
    /// A new person of the tenant, as BlueID has them (people are created in BlueID, docs/13): their first sign-in makes BlueMail's
    /// copy and, with a mail licence, the mailbox. Returns BlueMail's id of the person.
    /// </summary>
    public async Task<Guid> SignInNewPersonAsync(Guid tenantId, string email, bool mailLicence = true)
    {
        var sub = Guid.NewGuid();
        using var c = BlueIdClient(BlueId.UserToken(sub.ToString(), tenantId.ToString(), email, licenses: mailLicence ? ["mail.standard"] : []));
        var r = await c.GetAsync("/api/v1/me");
        if (!r.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"first sign-in of {email}: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        }

        return sub;
    }

    /// <summary>The BlueID settings every BlueMail host needs (docs/13), pointing at the test BlueID.</summary>
    public IWebHostBuilder WithBlueId(IWebHostBuilder b)
    {
        _ = BlueIdApi; // writes the client key
        return b.UseSetting("BM_BLUEID_ISSUER", FakeBlueId.Issuer)
            .UseSetting("BM_BLUEID_RESOURCE", FakeBlueId.MailResource)
            .UseSetting("BM_BLUEID_KEY_FILE", _blueIdClientKey);
    }

    /// <summary>
    /// A shared mailbox or room as BlueID makes it (contract 1.19 section 13: they start at BlueID): a resource account in the test
    /// BlueID, then one directory sync of the tenant. Returns BlueMail's id of the shared mailbox / room.
    /// </summary>
    public async Task<Guid> AddResourceAccountAsync(Guid tenantId, string kind, string email, string name, int? capacity = null, string? location = null)
    {
        var tid = tenantId.ToString();
        BlueId.ServeTenant(tid, "", email[(email.IndexOf('@') + 1)..]);
        var sub = Guid.NewGuid().ToString();
        BlueId.PutUser(new FakeBlueId.DirectoryUser(sub, tid, email, name, [], AccountType: "RESOURCE",
            Resource: new FakeBlueId.DirectoryResource(kind, capacity, location)));
        await SyncBlueIdTenantAsync(tenantId);
        return Guid.Parse(sub);
    }

    /// <summary>One directory sync of the tenant from the test BlueID (docs/13 B1).</summary>
    public async Task SyncBlueIdTenantAsync(Guid tenantId)
    {
        await using var scope = BlueIdApi.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.BlueId.BlueIdDirectorySync>().SyncTenantAsync(tenantId.ToString(), null, default);
    }

    /// <summary>A client of <see cref="BlueIdApi"/> carrying the given BlueID access token.</summary>
    public HttpClient BlueIdClient(string accessToken)
    {
        var c = BlueIdApi.CreateClient();
        c.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        return c;
    }

    /// <summary>DNS as the domain wizard sees it in tests; tests add the records an administrator would publish.</summary>
    public FakeDomainDns Dns { get; } = new();
}

[CollectionDefinition(Name)]
public sealed class StackCollection : ICollectionFixture<StackFixture>
{
    public const string Name = "stack";
}
