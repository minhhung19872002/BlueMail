using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueMail.Application.Features.Admin.Tenants;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BlueMail.IntegrationTests;

[Collection(StackCollection.Name)]
public sealed class LoginTests(StackFixture stack)
{
    [Fact]
    public async Task Web_login_through_BlueID_gives_a_token_the_API_accepts()
    {
        var token = await OidcLogin.LoginAsync(stack, "minh@bluemail.test", StackFixture.UserPassword);
        using var api = OidcLogin.ApiClient(stack, token);
        var me = await api.GetFromJsonAsync<JsonElement>("/api/v1/me");
        me.GetProperty("success").GetBoolean().Should().BeTrue();
        me.GetProperty("data").GetProperty("email").GetString().Should().Be("minh@bluemail.test");
        me.GetProperty("data").GetProperty("locale").GetString().Should().Be("vi");
        me.GetProperty("data").GetProperty("timeZone").GetString().Should().Be("Asia/Ho_Chi_Minh", "user has none, tenant default applies");
    }

    [Fact]
    public async Task Api_without_token_answers_401_problem_json()
    {
        using var api = stack.Api.CreateClient();
        var r = await api.GetAsync("/api/v1/me");
        r.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        r.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be("unauthenticated");
    }

    [Fact]
    public async Task Error_text_follows_the_user_language_and_keeps_a_stable_code()
    {
        var token = await OidcLogin.LoginAsync(stack, "ngoc@bluemail.test", StackFixture.UserPassword);
        using var api = OidcLogin.ApiClient(stack, token);
        var r = await api.GetAsync("/api/v1/admin/users");
        r.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be("permission_denied");
        body.GetProperty("title").GetString().Should().Be("Bạn không có quyền thực hiện thao tác này.");
    }
}

[Collection(StackCollection.Name)]
public sealed class TenantIsolationTests(StackFixture stack)
{
    [Fact]
    public async Task Tenant_admin_sees_only_own_tenant_users()
    {
        var admin = await OidcLogin.LoginAsync(stack, "olivia@acme.test", StackFixture.UserPassword);
        using var api = OidcLogin.ApiClient(stack, admin);
        var users = await api.GetFromJsonAsync<JsonElement>("/api/v1/admin/users?pageSize=200");
        var emails = users.GetProperty("data").GetProperty("items").EnumerateArray().Select(u => u.GetProperty("email").GetString()!).ToList();
        emails.Should().NotBeEmpty().And.OnlyContain(e => e.EndsWith("@acme.test", StringComparison.Ordinal));
        users.GetProperty("data").GetProperty("total").GetInt32().Should().Be(emails.Count);
    }

    [Fact]
    public async Task Ids_of_another_tenant_answer_404_on_every_endpoint()
    {
        Guid bluemailUser, bluemailMailbox;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            bluemailUser = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "tuan@bluemail.test").Select(u => u.Id).SingleAsync();
            bluemailMailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == bluemailUser).Select(m => m.Id).SingleAsync();
        }

        var acmeAdmin = await OidcLogin.LoginAsync(stack, "olivia@acme.test", StackFixture.UserPassword);
        using var api = OidcLogin.ApiClient(stack, acmeAdmin);
        (await api.GetAsync($"/api/v1/mail/labels?mailboxId={bluemailMailbox}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await api.GetAsync("/api/v1/admin/tenants")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "tenant admins are not platform admins");

        await using var check = stack.ApiScope();
        var db2 = check.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        (await db2.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == bluemailUser)).Status.Should().Be(Domain.Identity.UserStatus.Active);
    }

    [Fact]
    public async Task Global_filter_returns_nothing_when_no_tenant_is_set()
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        (await db.Users.CountAsync()).Should().Be(0, "closed by default");
        (await db.Users.IgnoreQueryFilters().CountAsync()).Should().BeGreaterThan(20);
    }

    [Fact]
    public async Task Own_mailbox_has_system_labels_with_counts_from_rows()
    {
        // A new person: other tests send the sample people mail.
        var tid = Guid.NewGuid().ToString();
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(Guid.NewGuid().ToString(), tid, $"empty-{tid[..8]}@bid.test", licenses: ["mail.standard"]));
        var labels = await api.GetFromJsonAsync<JsonElement>("/api/v1/mail/labels");
        var keys = labels.GetProperty("data").GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("systemKey").GetString()).ToList();
        keys.Should().Contain(SystemLabels.All);
        labels.GetProperty("data").GetProperty("usedBytes").GetInt64().Should().Be(0);
    }

    [Fact]
    public async Task Platform_admin_lists_all_tenants()
    {
        var token = await OidcLogin.LoginAsync(stack, StackFixture.PlatformAdmin, StackFixture.PlatformAdminPassword);
        using var api = OidcLogin.ApiClient(stack, token);
        var tenants = await api.GetFromJsonAsync<JsonElement>("/api/v1/admin/tenants");
        tenants.GetProperty("data").GetProperty("items").EnumerateArray().Select(t => t.GetProperty("code").GetString())
            .Should().Contain(["bluemail", "acme", "platform"]);
    }
}

[Collection(StackCollection.Name)]
public sealed class ConstraintTests(StackFixture stack)
{
    [Fact]
    public async Task Parallel_uid_allocation_never_duplicates()
    {
        Guid tenantId, userId, inbox;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var u = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == "anna@bluemail.test");
            (tenantId, userId) = (u.TenantId, u.Id);
            var mb = await db.Mailboxes.IgnoreQueryFilters().SingleAsync(m => m.OwnerId == userId);
            inbox = await db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == mb.Id && l.SystemKey == SystemLabels.Inbox).Select(l => l.Id).SingleAsync();
        }

        using var gate = new SemaphoreSlim(0);
        var tasks = Enumerable.Range(0, 40).Select(async _ =>
        {
            await using var scope = stack.ApiScope();
            var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
            var access = await store.OpenAsync(tenantId, userId, null);
            await gate.WaitAsync();
            return await store.AllocateUidsAsync(access, inbox, 1, CancellationToken.None);
        }).ToList();
        gate.Release(40);
        var uids = await Task.WhenAll(tasks);
        uids.Should().OnlyHaveUniqueItems().And.HaveCount(40);
        (uids.Max() - uids.Min()).Should().Be(39, "consecutive, no gaps");
    }

    [Fact]
    public async Task Parallel_modseq_allocation_never_duplicates()
    {
        Guid tenantId, userId;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var u = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == "kenji@bluemail.test");
            (tenantId, userId) = (u.TenantId, u.Id);
        }

        using var gate = new SemaphoreSlim(0);
        var tasks = Enumerable.Range(0, 40).Select(async _ =>
        {
            await using var scope = stack.ApiScope();
            var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
            var access = await store.OpenAsync(tenantId, userId, null);
            await gate.WaitAsync();
            return await store.NextModseqAsync(access, CancellationToken.None);
        }).ToList();
        gate.Release(40);
        var values = await Task.WhenAll(tasks);
        values.Should().OnlyHaveUniqueItems();
        (values.Max() - values.Min()).Should().Be(39);
    }

    [Fact]
    public async Task One_domain_belongs_to_one_tenant_even_under_parallel_creation()
    {
        using var gate = new SemaphoreSlim(0);
        var tasks = Enumerable.Range(0, 3).Select(async i =>
        {
            await using var scope = stack.ApiScope();
            var tenants = scope.ServiceProvider.GetRequiredService<TenantProvisioning>();
            await gate.WaitAsync();
            try
            {
                await tenants.CreateAsync(new NewTenant($"race{i}", $"Race {i}", "race-domain.test", "en", "UTC"), CancellationToken.None);
                return "ok";
            }
            catch (Application.Common.AppException ex)
            {
                return ex.Code;
            }
        }).ToList();
        gate.Release(3);
        var results = await Task.WhenAll(tasks);
        results.Count(r => r == "ok").Should().Be(1);
        results.Count(r => r == "domain_taken").Should().Be(2);
    }

    /// <summary>A database of its own with every table: what is broken in its audit chain stays there.</summary>
    private async Task<Func<string, BlueMail.Infrastructure.Persistence.BlueMailDbContext>> OwnDatabaseAsync()
    {
        NpgsqlConnection.ClearAllPools(); // the idle connections of earlier tests can be all that PostgreSQL allows
        var name = "audit_" + Guid.NewGuid().ToString("N")[..8];
        await stack.SqlAsync($"CREATE DATABASE {name}");
        var cs = new NpgsqlConnectionStringBuilder(stack.ConnectionString) { Database = name, Pooling = false };
        await using (var c = new NpgsqlConnection(cs.ConnectionString))
        {
            await c.OpenAsync();
            await new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS unaccent; CREATE EXTENSION IF NOT EXISTS pg_trgm; CREATE EXTENSION IF NOT EXISTS pgcrypto;", c).ExecuteNonQueryAsync();
        }

        BlueMail.Infrastructure.Persistence.BlueMailDbContext Open(string more)
        {
            var b = new DbContextOptionsBuilder<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            b.UseNpgsql(cs.ConnectionString + more, n => n.MigrationsHistoryTable("__ef_migrations", "public")).UseSnakeCaseNamingConvention().UseOpenIddict<Guid>();
            return new BlueMail.Infrastructure.Persistence.BlueMailDbContext(b.Options, new BlueMail.Infrastructure.Tenancy.TenantContext());
        }

        await using var db = Open("");
        await db.Database.MigrateAsync();
        return Open;
    }
    [Fact]
    public async Task A_serializable_change_is_audited_when_every_connection_of_the_pool_is_in_use()
    {
        // It asked for a second one while everybody else waited for the chain with theirs: all of them stood still until the time limit.
        var open = await OwnDatabaseAsync();
        await using var db = open(";Pooling=true;Maximum Pool Size=1;Timeout=3");
        await using (var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await new AuditWriter(db).WriteAsync(new AuditEntry("test.full_pool", AuditResult.Success));
            await tx.CommitAsync();
        }

        (await new AuditChainVerifier(db).VerifyAsync()).Valid.Should().BeTrue();
    }

    [Fact]
    public async Task A_break_of_the_audit_chain_already_reported_does_not_hide_a_later_one()
    {
        // A chain forked by an earlier version failed the nightly check at the same row for ever: a row changed later was never named.
        var open = await OwnDatabaseAsync();
        await using var db = open("");
        var writer = new AuditWriter(db);
        for (var i = 0; i < 6; i++)
        {
            await writer.WriteAsync(new AuditEntry("test.row", AuditResult.Success, EntityId: i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        var ids = await db.AuditLogs.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
        async Task Forge(long id, string set)
        {
            await db.Database.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand($"""
                ALTER TABLE audit.audit_logs DISABLE TRIGGER trg_audit_logs_no_update;
                UPDATE audit.audit_logs SET {set} WHERE id = {id};
                ALTER TABLE audit.audit_logs ENABLE TRIGGER trg_audit_logs_no_update;
                """, (NpgsqlConnection)db.Database.GetDbConnection());
            await cmd.ExecuteNonQueryAsync();
            await db.Database.CloseConnectionAsync();
            db.ChangeTracker.Clear();
        }

        // The fork: row 3 links to row 1, with a hash that fits; row 4 links to it.
        var (first, third, fourth) = (await db.AuditLogs.AsNoTracking().SingleAsync(x => x.Id == ids[1]), await db.AuditLogs.AsNoTracking().SingleAsync(x => x.Id == ids[3]),
            await db.AuditLogs.AsNoTracking().SingleAsync(x => x.Id == ids[4]));
        third.PrevHash = first.Hash;
        third.Hash = AuditWriter.ComputeHash(third);
        await Forge(third.Id, $"prev_hash = '\\x{Convert.ToHexString(third.PrevHash)}', hash = '\\x{Convert.ToHexString(third.Hash)}'");
        fourth.PrevHash = third.Hash;
        fourth.Hash = AuditWriter.ComputeHash(fourth);
        await Forge(fourth.Id, $"prev_hash = '\\x{Convert.ToHexString(fourth.PrevHash)}', hash = '\\x{Convert.ToHexString(fourth.Hash)}'");
        var fifth = await db.AuditLogs.AsNoTracking().SingleAsync(x => x.Id == ids[5]);
        fifth.PrevHash = fourth.Hash;
        await Forge(fifth.Id, $"prev_hash = '\\x{Convert.ToHexString(fifth.PrevHash)}', hash = '\\x{Convert.ToHexString(AuditWriter.ComputeHash(fifth))}'");

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddScoped(_ => open(""));
        services.AddScoped<AuditChainVerifier>();
        services.AddScoped<AuditWriter>();
        await using var provider = services.BuildServiceProvider();
        var nightly = ActivatorUtilities.CreateInstance<Application.Jobs.PeriodicJobs>(stack.Api.Services, provider.GetRequiredService<IServiceScopeFactory>());
        var check = () => nightly.CheckAuditChainAsync(default);
        await check.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*row {ids[3]} *(3 rows*", "it is said once");
        await check.Should().NotThrowAsync("nothing is new");

        await Forge(ids[5], "action = 'forged'");
        (await check.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain($"row {ids[5]} ").And.NotContain($"row {ids[3]} ");
        await check.Should().NotThrowAsync();
        await Forge(ids[3], "action = 'forged too'"); // the row known as broken is changed again
        await check.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*row {ids[3]} *");
        (await db.AuditLogs.CountAsync(x => x.Action == "audit.chain_break")).Should().Be(3);
    }

    [Fact]
    public async Task Audit_chain_stays_valid_under_parallel_writers_and_refuses_edits()
    {
        using var gate = new SemaphoreSlim(0);
        var tasks = Enumerable.Range(0, 25).Select(async i =>
        {
            await using var scope = stack.ApiScope();
            var audit = scope.ServiceProvider.GetRequiredService<AuditWriter>();
            await gate.WaitAsync();
            await audit.WriteAsync(new AuditEntry("test.parallel", AuditResult.Success, Entity: "n", EntityId: i.ToString(),
                NewValueJson: $"{{ \"z\": {i}, \"a\": \"Tiếng Việt\" }}"));
        }).ToList();
        gate.Release(25);
        await Task.WhenAll(tasks);

        // BUG-758: a serializable transaction sees the rows of its start; its audit row linked to one that others had followed meanwhile.
        await using (var early = stack.ApiScope())
        await using (var late = stack.ApiScope())
        {
            var db = early.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            await db.Tenants.IgnoreQueryFilters().CountAsync(); // what it sees is fixed now
            await late.ServiceProvider.GetRequiredService<AuditWriter>().WriteAsync(new AuditEntry("test.meanwhile", AuditResult.Success));
            var audit = early.ServiceProvider.GetRequiredService<AuditWriter>();
            await audit.WriteAsync(new AuditEntry("test.serializable", AuditResult.Success, EntityId: "1"));
            await audit.WriteAsync(new AuditEntry("test.serializable", AuditResult.Success, EntityId: "2"));
            await tx.CommitAsync();
        }

        await using var verifyScope = stack.ApiScope();
        var verification = await verifyScope.ServiceProvider.GetRequiredService<AuditChainVerifier>().VerifyAsync();
        verification.Valid.Should().BeTrue();
        verification.Checked.Should().BeGreaterThanOrEqualTo(25);

        await using var conn = new NpgsqlConnection(stack.ConnectionString);
        await conn.OpenAsync();
        var update = async () => await new NpgsqlCommand("UPDATE audit.audit_logs SET action = 'forged' WHERE id = (SELECT min(id) FROM audit.audit_logs)", conn).ExecuteNonQueryAsync();
        await update.Should().ThrowAsync<PostgresException>().WithMessage("*append-only*");
        var delete = async () => await new NpgsqlCommand("DELETE FROM audit.audit_logs", conn).ExecuteNonQueryAsync();
        await delete.Should().ThrowAsync<PostgresException>();

        // BUG-759: somebody with the database itself can switch the trigger off; the nightly check says which row was changed.
        var nightly = stack.Api.Services.GetRequiredService<Application.Jobs.PeriodicJobs>();
        await nightly.CheckAuditChainAsync(default);
        await using var pick = new NpgsqlCommand("SELECT id, action FROM audit.audit_logs ORDER BY id OFFSET 3 LIMIT 1", conn);
        long id;
        string action;
        await using (var r = await pick.ExecuteReaderAsync())
        {
            await r.ReadAsync();
            (id, action) = (r.GetInt64(0), r.GetString(1));
        }

        async Task Forge(string to) => await stack.SqlAsync("ALTER TABLE audit.audit_logs DISABLE TRIGGER trg_audit_logs_no_update; "
            + $"UPDATE audit.audit_logs SET action = '{to}' WHERE id = {id}; ALTER TABLE audit.audit_logs ENABLE TRIGGER trg_audit_logs_no_update");
        await Forge("forged");
        try
        {
            await FluentActions.Awaiting(() => nightly.CheckAuditChainAsync(default)).Should().ThrowAsync<InvalidOperationException>().WithMessage($"*row {id} *(3 rows*");
        }
        finally
        {
            await Forge(action);
        }

        await nightly.CheckAuditChainAsync(default);
    }

    [Fact]
    public async Task Search_finds_names_and_addresses_with_underscores_percents_and_backslashes()
    {
        // BUG-676: Npgsql writes ESCAPE '' unless the escape character is named, so "john_doe" was looked for as "john\\_doe": nobody
        // was found, in the recipient field, the contacts, the directory and the administration.
        var token = await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword);
        using var api = OidcLogin.ApiClient(stack, token);
        await using var scope = stack.ApiScope();
        var user = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "ngoc@bluemail.test");
        var name = await user.Select(u => u.DisplayName).SingleAsync();
        try
        {
            await user.ExecuteUpdateAsync(u => u.SetProperty(x => x.DisplayName, "BLUE\\ngoc_an 100%"));
            foreach (var path in new[] { "/api/v1/admin/users?search=", "/api/v1/mail/compose/suggest?q=", "/api/v1/contacts/directory?q=" })
            {
                foreach (var term in new[] { "ngoc_an", "100%", "BLUE\\ngoc" })
                {
                    (await api.GetStringAsync(path + Uri.EscapeDataString(term))).Should().Contain("ngoc@bluemail.test", path + term);
                }

                (await api.GetStringAsync(path + Uri.EscapeDataString("ngo__an"))).Should().NotContain("ngoc@bluemail.test", "an underscore is not \"any character\": " + path);
            }

            (await api.PostAsJsonAsync("/api/v1/contacts", new { displayName = "John", emails = new[] { new { label = "work", value = "john_doe@doitac.test" } }, phones = Array.Empty<object>() }))
                .EnsureSuccessStatusCode();
            (await api.GetStringAsync("/api/v1/contacts?q=john_doe")).Should().Contain("john_doe@doitac.test");
            (await api.GetStringAsync("/api/v1/mail/compose/suggest?q=john_doe")).Should().Contain("john_doe@doitac.test");
        }
        finally
        {
            await user.ExecuteUpdateAsync(u => u.SetProperty(x => x.DisplayName, name));
        }
    }

    [Fact]
    public async Task Nul_characters_in_query_are_refused_at_the_door()
    {
        var token = await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword);
        using var api = OidcLogin.ApiClient(stack, token);
        var r = await api.GetAsync("/api/v1/admin/users?search=a%00b");
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("invalid_characters");
    }
}
