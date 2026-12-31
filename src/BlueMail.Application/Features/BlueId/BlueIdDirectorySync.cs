using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BlueID.AspNetCore;
using BlueMail.Domain.Common;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BlueMail.Application.Features.BlueId;

/// <summary>What one sync of a tenant did (logs and tests).</summary>
public sealed record DirectorySyncResult(string Tid, int People, int Removed, int Skipped, bool FullResync, int Groups = 0, int OrgUnits = 0);

/// <summary>
/// BlueMail's copy of each tenant's directory, kept up to date from BlueID (docs/13 B1, contract 1.19 sections 3.4 and 8.5):
/// the tenants BlueMail serves (<c>GET /internal/v1/tenants</c>), then per tenant a client-credentials token with
/// <c>tenant=&lt;tid&gt;</c>, its verified domains and the users delta since the last round. Each person becomes or stays a
/// user of the copy; a mail licence gives a mailbox (and unlocks it), losing it locks the mailbox; a disabled or deleted person
/// gets a new security stamp so open IMAP/SMTP connections end. Events (B2) do the same at once; this sync catches what an
/// event did not say (a new tenant, a missed event, aliases, names). Idempotent: running it twice changes nothing.
/// </summary>
public sealed class BlueIdDirectorySync(BlueMailDbContext db, BlueIdDirectoryMirror mirror, ISessionValidator sessions, MailStore.PgMailStore store, IHttpClientFactory http,
    BlueIdTokenClient tokens, IOptions<BlueIdOptions> options, BlueIdSettings settings, IMemoryCache cache, ILogger<BlueIdDirectorySync> log)
{
    private const string Directory = "/directory";

    private string Base => settings.Issuer.TrimEnd('/');

    /// <summary>Every tenant BlueMail serves; failures of one tenant are recorded and do not stop the others.</summary>
    public async Task<IReadOnlyList<DirectorySyncResult>> SyncAllAsync(CancellationToken ct)
    {
        var results = new List<DirectorySyncResult>();
        foreach (var (tid, name) in await ListTenantsAsync(ct))
        {
            try
            {
                results.Add(await SyncTenantAsync(tid, name, ct));
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(e, "Directory sync of BlueID tenant {Tid} failed; the next run retries", tid);
                await RecordErrorAsync(tid, e.Message, ct);
            }
        }

        return results;
    }

    /// <summary>The tenants BlueID says BlueMail serves (active, with a live subscription to a mail SKU).</summary>
    public async Task<IReadOnlyList<(string Tid, string Name)>> ListTenantsAsync(CancellationToken ct)
    {
        var token = await tokens.GetAsync(Base + Directory, "internal.tenants.read", ct);
        var list = new List<(string, string)>();
        string? cursor = null;
        do
        {
            using var page = await GetAsync(token, "/internal/v1/tenants?top=200" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct);
            var data = Data(page.RootElement);
            foreach (var t in Items(data))
            {
                list.Add((t.GetProperty("id").GetString()!, Str(t, "name") ?? ""));
            }

            cursor = Str(data, "nextCursor");
        }
        while (cursor is not null);

        return list;
    }

    /// <summary>
    /// One tenant's sync. One at a time per tenant across processes: the periodic round and the jobs BlueID events queue would
    /// otherwise insert the same domain, person or group side by side and read the same delta token (a PostgreSQL session lock,
    /// released at the end or with the connection).
    /// </summary>
    public async Task<DirectorySyncResult> SyncTenantAsync(string tid, string? name, CancellationToken ct)
    {
        object[] key = ["bluemail.blueid-sync:" + tid];
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_lock(hashtextextended({0}, 0))", key, ct);
            try
            {
                return await SyncTenantLockedAsync(tid, name, ct);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(hashtextextended({0}, 0))", key, CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<DirectorySyncResult> SyncTenantLockedAsync(string tid, string? name, CancellationToken ct)
    {
        var tenantId = await mirror.EnsureTenantAsync(tid, name, ct);
        await SyncDomainsAsync(tenantId, await TenantTokenAsync(tid, ct), ct);
        var units = await SyncOrgUnitsAsync(tid, tenantId, ct); // before the people, who name their unit

        var state = await db.BlueIdSyncStates.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.TenantId == tenantId, ct);
        if (state is null)
        {
            state = new BlueIdSyncState { TenantId = tenantId, Tid = tid };
            db.BlueIdSyncStates.Add(state);
        }

        var (people, removed, skipped, full) = (0, 0, 0, state.UsersDeltaToken is null);
        var waiting = new List<JsonElement>(); // people that could not be applied: again at the end of the round
        var listed = new HashSet<Guid>(); // a first round lists every live person (contract 8.5): the others are no longer live (R11)
        var path = "/directory/v1/users/delta" + (state.UsersDeltaToken is null ? "" : "?deltaToken=" + Uri.EscapeDataString(state.UsersDeltaToken));
        while (true)
        {
            JsonDocument page;
            try
            {
                // A large tenant takes longer than one token lives: a fresh one per page (cached until near expiry), and once more
                // after a 401 (BlueID ends a token early when the tenant's subscription changes, contract 3.4).
                try
                {
                    page = await GetAsync(await TenantTokenAsync(tid, ct), path, ct);
                }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
                {
                    cache.Remove(("bid-dir-token", tid));
                    page = await GetAsync(await TenantTokenAsync(tid, ct), path, ct);
                }
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Gone && state.UsersDeltaToken is not null)
            {
                // delta_token_expired (30 days unused): read everything again (contract 8.5).
                log.LogInformation("Users delta token of BlueID tenant {Tid} expired; full resync", tid);
                state.UsersDeltaToken = null;
                full = true;
                listed.Clear();
                waiting.Clear();
                path = "/directory/v1/users/delta";
                continue;
            }

            using (page)
            {
                var data = Data(page.RootElement);
                foreach (var item in Items(data))
                {
                    if (item.TryGetProperty("id", out var listedId) && listedId.GetString() is { } listedSub)
                    {
                        listed.Add(BlueIdKeys.Of(listedSub));
                    }

                    if (!await TryAsync(state, item, waiting, TakeAsync, ct))
                    {
                        waiting.Add(item.Clone());
                    }
                }

                // Each person is saved as it is applied; letting the change tracker keep them all made every save of a large first round
                // slower than the last (Acme dev, 10 000 people: 2 s per page at the start, 17 s at the end). Only the round's state stays.
                await db.SaveChangesAsync(ct);
                foreach (var entry in db.ChangeTracker.Entries().Where(e => !ReferenceEquals(e.Entity, state)).ToList())
                {
                    entry.State = EntityState.Detached;
                }

                if (Str(data, "nextCursor") is { } next)
                {
                    path = "/directory/v1/users/delta?cursor=" + Uri.EscapeDataString(next);
                    continue;
                }

                removed += await CheckNeverListedAsync(tid, tenantId, state, listed, TakeAsync, ct); // before the second try: an address may be free now
                waiting = await AgainAsync(state, waiting, TakeAsync, ct);
                if (waiting.Count == 0) // else the next round lists them once more
                {
                    state.UsersDeltaToken = Str(data, "deltaToken") ?? state.UsersDeltaToken;
                }

                break;
            }
        }

        async Task TakeAsync(JsonElement item)
        {
            switch (await ApplyAsync(tid, tenantId, state, item, ct))
            {
                case Applied.Person: people++; break;
                case Applied.Removed: removed++; break;
                default: skipped++; break;
            }
        }

        if (full)
        {
            removed += await MarkAbsentAsync(tenantId, listed, ct);
        }

        state.Tid = tid;
        await db.SaveChangesAsync(ct);
        var (groups, groupsLeft) = await SyncGroupsAsync(tid, tenantId, state, ct);
        state.LastSyncAt = DateTimeOffset.UtcNow;
        state.LastError = waiting.Count + groupsLeft == 0 ? null : $"{waiting.Count} people and {groupsLeft} groups could not be taken over; the next round tries again";
        await db.SaveChangesAsync(ct);
        log.LogInformation("Directory of BlueID tenant {Tid}: {People} people, {Removed} removed, {Skipped} skipped, {Groups} groups, {Units} org units{Full}", tid,
            people, removed, skipped, groups, units, full ? " (full)" : "");
        return new DirectorySyncResult(tid, people, removed, skipped, full, groups, units);
    }

    /// <summary>So many failures in one round are not about single people or groups (the database is away): the round ends.</summary>
    private const int MaxFailures = 20;

    /// <summary>
    /// One person or group. One that fails (an address someone else still has) ended the tenant's round at the same place every time:
    /// nobody after it got a mailbox, lost a licence or was locked out any more (BUG-511).
    /// </summary>
    private async Task<bool> TryAsync(BlueIdSyncState state, JsonElement item, List<JsonElement> failed, Func<JsonElement, Task> apply, CancellationToken ct)
    {
        try
        {
            await apply(item);
            return true;
        }
        catch (Exception e) when ((e is not OperationCanceledException || !ct.IsCancellationRequested) && failed.Count < MaxFailures)
        {
            log.LogWarning(e, "BlueID directory item {Id} could not be taken over", Str(item, "id"));
            db.ChangeTracker.Clear(); // or the row that failed fails every later save; the round's own state stays
            db.Entry(state).State = await db.BlueIdSyncStates.IgnoreQueryFilters().AnyAsync(s => s.TenantId == state.TenantId, ct) ? EntityState.Modified : EntityState.Added;
            return false;
        }
    }

    /// <summary>Those that failed once more: an address its holder gave up later in the round is free now. Returns those still failing.</summary>
    private async Task<List<JsonElement>> AgainAsync(BlueIdSyncState state, List<JsonElement> waiting, Func<JsonElement, Task> apply, CancellationToken ct)
    {
        var left = new List<JsonElement>();
        foreach (var item in waiting)
        {
            if (!await TryAsync(state, item, left, apply, ct))
            {
                left.Add(item);
            }
        }

        return left;
    }

    /// <summary>
    /// The tenant's org units (contract 1.19 section 8.4, <c>GET /directory/v1/orgUnits</c>): the whole tree each round (it is small);
    /// BlueID's ids give the keys, names and parents follow, units gone at BlueID are deleted. Department policies and legal holds
    /// (docs/00 D22) use them; people get theirs from <c>orgUnitId</c>.
    /// </summary>
    private async Task<int> SyncOrgUnitsAsync(string tid, Guid tenantId, CancellationToken ct)
    {
        var tree = new Dictionary<Guid, (Guid? Parent, string Name)>();
        var path = "/directory/v1/orgUnits";
        while (true)
        {
            using var page = await GetAsync(await TenantTokenAsync(tid, ct), path, ct);
            var data = Data(page.RootElement);
            foreach (var item in Items(data))
            {
                if (Str(item, "id") is { } id && Str(item, "name") is { Length: > 0 } unitName)
                {
                    tree[BlueIdKeys.Of(id)] = (Str(item, "parentId") is { } parent ? BlueIdKeys.Of(parent) : null, unitName.Trim());
                }
            }

            if (Str(data, "nextCursor") is not { } next)
            {
                break;
            }

            path = "/directory/v1/orgUnits?cursor=" + Uri.EscapeDataString(next);
        }

        var rows = await db.OrgUnits.IgnoreQueryFilters().Where(o => o.TenantId == tenantId).ToDictionaryAsync(o => o.Id, ct);
        foreach (var (id, (parent, unitName)) in tree)
        {
            // A parent BlueID did not list would break the tree's foreign key: the unit sits at the top then.
            var parentId = parent is { } p && tree.ContainsKey(p) ? parent : null;
            if (rows.TryGetValue(id, out var row))
            {
                (row.ParentId, row.Name, row.DeletedAt) = (parentId, unitName, null);
            }
            else
            {
                db.OrgUnits.Add(new OrgUnit { Id = id, TenantId = tenantId, ParentId = parentId, Name = unitName });
            }
        }

        foreach (var gone in rows.Values.Where(o => !tree.ContainsKey(o.Id) && o.DeletedAt == null))
        {
            gone.DeletedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        return tree.Count;
    }

    /// <summary>
    /// BlueID groups with a mail address (contract 8.3 types DISTRIBUTION, MAIL_SECURITY) become BlueMail mail groups: name,
    /// description, address and their people members follow BlueID (groups delta, <c>membersDelta</c>); who may post, moderation
    /// and outside members stay BlueMail's. A BlueMail group of the same address without a link is linked. People of nested
    /// groups become members too (<see cref="GroupMember.ViaNestedGroup"/>, from <c>transitiveMembers</c>): a nested group's own
    /// change shows only in its delta, so after any membership change every group with nesting is worked out again.
    /// </summary>
    private async Task<(int Count, int Left)> SyncGroupsAsync(string tid, Guid tenantId, BlueIdSyncState state, CancellationToken ct)
    {
        var full = state.GroupsDeltaToken is null;
        var seen = new Dictionary<Guid, HashSet<Guid>>(); // full round: the people each group has, to drop the others after
        var listed = new HashSet<string>(StringComparer.Ordinal); // full round: every group BlueID has, also one that could not be taken over
        var count = 0;
        var changed = false;
        var waiting = new List<JsonElement>();
        var path = "/directory/v1/groups/delta" + (full ? "" : "?deltaToken=" + Uri.EscapeDataString(state.GroupsDeltaToken!));
        while (true)
        {
            JsonDocument page;
            try
            {
                // Once more after a 401, as for people: again and again, a BlueID that refuses here was asked without end (BUG-432).
                try
                {
                    page = await GetAsync(await TenantTokenAsync(tid, ct), path, ct);
                }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
                {
                    cache.Remove(("bid-dir-token", tid));
                    page = await GetAsync(await TenantTokenAsync(tid, ct), path, ct);
                }
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Gone && !full)
            {
                state.GroupsDeltaToken = null;
                full = true;
                waiting.Clear();
                listed.Clear();
                path = "/directory/v1/groups/delta";
                continue;
            }

            using (page)
            {
                var data = Data(page.RootElement);
                foreach (var g in Items(data))
                {
                    changed |= g.TryGetProperty("membersDelta", out _) || g.TryGetProperty("@removed", out _);
                    if (Str(g, "id") is { } groupId)
                    {
                        listed.Add(groupId);
                    }

                    if (!await TryAsync(state, g, waiting, TakeAsync, ct))
                    {
                        waiting.Add(g.Clone());
                    }
                }

                if (Str(data, "nextCursor") is { } next)
                {
                    path = "/directory/v1/groups/delta?cursor=" + Uri.EscapeDataString(next);
                    continue;
                }

                if (full)
                {
                    await RemoveAbsentGroupsAsync(tenantId, listed, ct); // before the second try: one that waits may want the address of one gone
                }

                waiting = await AgainAsync(state, waiting, TakeAsync, ct);
                if (waiting.Count == 0)
                {
                    state.GroupsDeltaToken = Str(data, "deltaToken") ?? state.GroupsDeltaToken;
                }

                break;
            }
        }

        async Task TakeAsync(JsonElement g)
        {
            if (await ApplyGroupAsync(tenantId, g, full ? seen : null, ct))
            {
                count++;
            }
        }

        // After a full round, people who are no longer members of a group BlueID listed go (the first round names every member).
        foreach (var (groupId, members) in seen)
        {
            var stale = await db.GroupMembers.IgnoreQueryFilters()
                .Where(m => m.GroupId == groupId && m.UserId != null && m.DeletedAt == null && !m.ViaNestedGroup && !members.Contains(m.UserId.Value)).ToListAsync(ct);
            foreach (var m in stale)
            {
                m.DeletedAt = DateTimeOffset.UtcNow;
            }
        }

        await db.SaveChangesAsync(ct);
        if (full || changed)
        {
            await SyncNestedMembersAsync(tid, tenantId, ct);
        }

        await SyncGroupMailboxAccessAsync(tenantId, ct);

        return (count, waiting.Count);
    }

    /// <summary>
    /// The mailbox of a collaboration group (contract 1.84 section 8.7, P-MAIL-27), once however often it is asked. One of the same address
    /// BlueMail had on its own becomes the group's with its mail; one closed with its group opens again when BlueID restores the group.
    /// </summary>
    private async Task EnsureGroupMailboxAsync(Group group, CancellationToken ct)
    {
        var box = await db.SharedMailboxes.IgnoreQueryFilters().Where(s => s.GroupId == group.Id)
                      .OrderBy(s => s.DeletedAt != null).ThenByDescending(s => s.DeletedAt).FirstOrDefaultAsync(ct)
                  ?? await db.SharedMailboxes.IgnoreQueryFilters()
                      .FirstOrDefaultAsync(s => s.TenantId == group.TenantId && s.Email == group.Email && s.BlueIdSub == null && s.GroupId == null && s.DeletedAt == null, ct);
        if (box is null)
        {
            // Mail a member sends as the group is kept in its Sent, so the others see it was answered.
            box = new SharedMailbox { Id = BlueIdKeys.Of(group.BlueIdGroupId!), TenantId = group.TenantId, SaveSentAs = true, SaveSentOnBehalf = true };
            db.SharedMailboxes.Add(box);
        }

        box.GroupId = group.Id;
        box.DeletedAt = null;
        box.Email = group.Email;
        box.Name = group.Name;
        await db.SaveChangesAsync(ct);
        await store.ProvisionMailboxAsync(group.TenantId, box.Id, MailboxOwnerKind.Shared, ct);
        await db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == group.TenantId && m.OwnerId == box.Id && m.LockReason == GroupDeleted)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.LockedAt, (DateTimeOffset?)null).SetProperty(m => m.LockReason, (string?)null), ct);
    }

    /// <summary>
    /// A full round lists the groups BlueID has and says nothing of one deleted since the last round: its mailbox stayed open and it took
    /// mail for ever (BUG-1042). A full round comes with every person newly listed, not only when the token is too old.
    /// </summary>
    private async Task RemoveAbsentGroupsAsync(Guid tenantId, HashSet<string> listed, CancellationToken ct)
    {
        foreach (var group in await db.Groups.IgnoreQueryFilters()
            .Where(g => g.TenantId == tenantId && g.BlueIdGroupId != null && g.DeletedAt == null && !listed.Contains(g.BlueIdGroupId)).ToListAsync(ct))
        {
            await RemoveGroupAsync(group, ct);
            log.LogInformation("BlueID group {Id} is no longer listed in a full round, treated as deleted", group.BlueIdGroupId);
        }
    }

    private async Task RemoveGroupAsync(Group group, CancellationToken ct)
    {
        group.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await CloseGroupMailboxAsync(group, ct);
    }

    /// <summary>Lock reason of a collaboration group's mailbox after the group was deleted at BlueID: its mail is kept for a restore.</summary>
    public const string GroupDeleted = "group_deleted";

    /// <summary>The group is gone (for now: BlueID may restore it): nobody opens its mailbox, its address is free, its mail stays.</summary>
    private async Task CloseGroupMailboxAsync(Group group, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await db.Mailboxes.IgnoreQueryFilters()
            .Where(m => m.TenantId == group.TenantId && m.LockedAt == null && db.SharedMailboxes.IgnoreQueryFilters().Any(s => s.Id == m.OwnerId && s.GroupId == group.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.LockedAt, now).SetProperty(m => m.LockReason, GroupDeleted), ct);
        await db.SharedMailboxes.IgnoreQueryFilters().Where(s => s.GroupId == group.Id && s.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.DeletedAt, now), ct);
    }

    /// <summary>Who may open the mailboxes of collaboration groups and write as them: the groups' people, no one else.</summary>
    private async Task SyncGroupMailboxAccessAsync(Guid tenantId, CancellationToken ct)
    {
        var boxes = await db.SharedMailboxes.IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenantId && s.GroupId != null)
            .Select(s => new { s.Id, GroupId = s.GroupId!.Value, Open = s.DeletedAt == null }).ToListAsync(ct);
        if (boxes.Count == 0)
        {
            return;
        }

        var groupIds = boxes.Where(b => b.Open).Select(b => b.GroupId).ToList();
        var people = (await db.GroupMembers.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == tenantId && groupIds.Contains(m.GroupId) && m.UserId != null && m.DeletedAt == null)
            .Select(m => new { m.GroupId, UserId = m.UserId!.Value }).ToListAsync(ct)).ToLookup(m => m.GroupId, m => m.UserId);
        var boxIds = boxes.Select(b => b.Id).ToList();
        var access = (await db.SharedMailboxMembers.IgnoreQueryFilters().Where(m => m.TenantId == tenantId && boxIds.Contains(m.SharedMailboxId) && m.DeletedAt == null)
            .ToListAsync(ct)).ToLookup(m => m.SharedMailboxId);
        var touched = new HashSet<Guid>();
        foreach (var box in boxes)
        {
            var wanted = box.Open ? people[box.GroupId].ToHashSet() : [];
            foreach (var m in access[box.Id])
            {
                if (!wanted.Remove(m.UserId))
                {
                    m.DeletedAt = DateTimeOffset.UtcNow;
                    touched.Add(m.UserId);
                }
                else if (!m.CanRead || !m.CanSendAs)
                {
                    (m.CanRead, m.CanSendAs) = (true, true);
                    touched.Add(m.UserId);
                }
            }

            foreach (var who in wanted)
            {
                db.SharedMailboxMembers.Add(new SharedMailboxMember { TenantId = tenantId, SharedMailboxId = box.Id, UserId = who, CanRead = true, CanSendAs = true });
                touched.Add(who);
            }
        }

        await db.SaveChangesAsync(ct);
        foreach (var who in touched)
        {
            await sessions.InvalidateUserAsync(who); // what a session may open was decided at sign-in
        }
    }

    /// <summary>People who are members of a mail group only through nested BlueID groups (contract 8.4 transitiveMembers).</summary>
    private async Task SyncNestedMembersAsync(string tid, Guid tenantId, CancellationToken ct)
    {
        var groups = await db.Groups.IgnoreQueryFilters()
            .Where(g => g.TenantId == tenantId && g.BlueIdGroupId != null && g.DeletedAt == null
                        && (g.BlueIdNestedGroups.Count > 0 || db.GroupMembers.Any(m => m.GroupId == g.Id && m.ViaNestedGroup && m.DeletedAt == null)))
            .Select(g => new { g.Id, g.BlueIdGroupId, Nested = g.BlueIdNestedGroups.Count > 0 }).ToListAsync(ct);
        foreach (var group in groups)
        {
            var everyone = new HashSet<Guid>();
            var gone = false;
            if (group.Nested)
            {
                var path = $"/directory/v1/groups/{Uri.EscapeDataString(group.BlueIdGroupId!)}/transitiveMembers";
                while (path is not null)
                {
                    JsonDocument page;
                    try
                    {
                        page = await GetAsync(await TenantTokenAsync(tid, ct), path, ct);
                    }
                    catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
                    {
                        gone = true; // deleted at BlueID since the delta: the next round removes the group
                        break;
                    }

                    using var _ = page;
                    var data = Data(page.RootElement);
                    everyone.UnionWith(Items(data).Where(m => (Str(m, "type") ?? "user") == "user" && Str(m, "id") is not null).Select(m => BlueIdKeys.Of(Str(m, "id")!)));
                    path = Str(data, "nextCursor") is { } next ? $"/directory/v1/groups/{Uri.EscapeDataString(group.BlueIdGroupId!)}/transitiveMembers?cursor={Uri.EscapeDataString(next)}" : null;
                }
            }

            if (gone)
            {
                continue;
            }

            everyone = [.. await InCopyAsync(tenantId, everyone, ct)];
            var rows = await db.GroupMembers.IgnoreQueryFilters().Where(m => m.GroupId == group.Id && m.UserId != null && m.DeletedAt == null).ToListAsync(ct);
            foreach (var left in rows.Where(m => m.ViaNestedGroup && !everyone.Contains(m.UserId!.Value)))
            {
                left.DeletedAt = DateTimeOffset.UtcNow;
            }

            foreach (var who in everyone.Where(p => rows.All(m => m.UserId != p)))
            {
                db.GroupMembers.Add(new GroupMember { TenantId = tenantId, GroupId = group.Id, UserId = who, Role = GroupMemberRole.Member, ViaNestedGroup = true });
            }

            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// BlueID 1.25: a deleted group is kept 30 days and may be restored with the same id. BlueMail's group comes back with its own
    /// settings (posting rules, outside members); the people and nested groups BlueID had come again in membersDelta.added
    /// (group.membership_changed follows group.restored), so the old ones are dropped first.
    /// </summary>
    private async Task<Group?> RestoredGroupAsync(string id, CancellationToken ct)
    {
        var group = await db.Groups.IgnoreQueryFilters().Where(x => x.BlueIdGroupId == id && x.DeletedAt != null)
            .OrderByDescending(x => x.DeletedAt).FirstOrDefaultAsync(ct);
        if (group is null)
        {
            return null;
        }

        group.DeletedAt = null;
        group.BlueIdNestedGroups = [];
        var now = DateTimeOffset.UtcNow;
        foreach (var m in await db.GroupMembers.IgnoreQueryFilters().Where(m => m.GroupId == group.Id && m.UserId != null && m.DeletedAt == null).ToListAsync(ct))
        {
            m.DeletedAt = now;
        }

        log.LogInformation("BlueID group {Id} restored: BlueMail group {Group} is back", id, group.Id);
        return group;
    }

    private async Task<bool> ApplyGroupAsync(Guid tenantId, JsonElement g, Dictionary<Guid, HashSet<Guid>>? seen, CancellationToken ct)
    {
        var id = g.GetProperty("id").GetString()!;
        var group = await db.Groups.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.BlueIdGroupId == id && x.DeletedAt == null, ct);
        var mail = Str(g, "mail")?.Trim().ToLowerInvariant();
        if (g.TryGetProperty("@removed", out _) || (mail is null && Str(g, "displayName") is not null))
        {
            // Deleted at BlueID, or no longer a mail group: BlueMail's group goes too.
            if (group is not null)
            {
                await RemoveGroupAsync(group, ct);
            }

            return false;
        }

        if (mail is not null)
        {
            group ??= await RestoredGroupAsync(id, ct);
            group ??= await db.Groups.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Email == mail && x.BlueIdGroupId == null && x.DeletedAt == null, ct);
            if (group is null)
            {
                group = new Group { Id = BlueIdKeys.Of(id), TenantId = tenantId, WhoCanPost = GroupPostPermission.Domain };
                db.Groups.Add(group);
            }

            group.BlueIdGroupId = id;
            group.Email = mail;
            group.Name = Str(g, "displayName") ?? mail;
            if (g.TryGetProperty("addresses", out var addresses) && addresses.ValueKind == JsonValueKind.Array)
            {
                // Contract 1.44. Kept here and not only asked by-address: a domain's catch-all comes before that question.
                group.BlueIdAliases = [.. addresses.EnumerateArray().Where(a => Str(a, "type") == "ALIAS").Select(a => Str(a, "address")?.Trim().ToLowerInvariant())
                    .OfType<string>().Where(a => a != mail).Distinct().Order(StringComparer.Ordinal)];
            }

            group.Description = Str(g, "description");
            group.Type = Str(g, "type") switch
            {
                "MAIL_SECURITY" => GroupType.Security,
                "COLLABORATION" => GroupType.Collaboration,
                _ => GroupType.Distribution,
            };
            await db.SaveChangesAsync(ct);
            if (group.Type == GroupType.Collaboration)
            {
                await EnsureGroupMailboxAsync(group, ct);
            }
        }

        if (group is null)
        {
            return false; // only a member change of a group BlueMail does not keep
        }

        if (g.TryGetProperty("membersDelta", out var delta) && delta.ValueKind == JsonValueKind.Object)
        {
            var members = await db.GroupMembers.IgnoreQueryFilters().Where(m => m.GroupId == group.Id && m.UserId != null && m.DeletedAt == null).ToListAsync(ct);
            var nested = new HashSet<string>(seen is not null ? [] : group.BlueIdNestedGroups, StringComparer.Ordinal); // a full round names them all
            nested.UnionWith(Members(delta, "added", "group"));
            nested.ExceptWith(Members(delta, "removed", "group"));
            group.BlueIdNestedGroups = [.. nested.Order(StringComparer.Ordinal)];
            foreach (var who in await InCopyAsync(tenantId, Members(delta, "added", "user").Select(BlueIdKeys.Of), ct))
            {
                if (members.FirstOrDefault(m => m.UserId == who) is { } had)
                {
                    had.ViaNestedGroup = false; // now a member in its own right
                }
                else
                {
                    var row = new GroupMember { TenantId = tenantId, GroupId = group.Id, UserId = who, Role = GroupMemberRole.Member };
                    db.GroupMembers.Add(row);
                    members.Add(row);
                }

                if (seen is not null)
                {
                    (seen.TryGetValue(group.Id, out var set) ? set : seen[group.Id] = []).Add(who);
                }
            }

            foreach (var who in Members(delta, "removed", "user").Select(BlueIdKeys.Of))
            {
                foreach (var m in members.Where(m => m.UserId == who))
                {
                    m.DeletedAt = DateTimeOffset.UtcNow;
                }
            }

            await db.SaveChangesAsync(ct);
        }
        else if (seen is not null)
        {
            seen.TryAdd(group.Id, []);
        }

        return true;
    }

    /// <summary>
    /// Those of these people the copy has. Guests (D52), shared mailboxes and rooms are in groups too and have no row of a person: one of
    /// them made the whole group fail at every round, and one in a nested group ended the tenant's round.
    /// </summary>
    private async Task<List<Guid>> InCopyAsync(Guid tenantId, IEnumerable<Guid> people, CancellationToken ct)
    {
        var ids = people.Distinct().ToList();
        return ids.Count == 0 ? ids : await db.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenantId && ids.Contains(u.Id)).Select(u => u.Id).ToListAsync(ct);
    }

    /// <summary>BlueID ids of one type (user or group) in a membersDelta list (contract 8.4 member objects).</summary>
    private static IEnumerable<string> Members(JsonElement delta, string name, string type) =>
        delta.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray()
                .Select(m => m.ValueKind == JsonValueKind.String ? (Type: "user", Id: m.GetString()) : (Type: Str(m, "type") ?? "user", Id: Str(m, "id")))
                .Where(m => m.Type == type && m.Id is not null).Select(m => m.Id!)
            : [];

    private enum Applied { Person, Removed, Skipped }

    /// <summary>
    /// After a complete first round (every page read, up to the delta token): people of the copy BlueID did not list are no longer live
    /// there (contract 8.5, docs/13 R11). Treated as deleted, so their address is free, and signed out; their mailbox and mail stay under
    /// the retention rules, and the copy comes back if BlueID lists the same sub again. Not a permanent deletion (that waits for
    /// <c>user.deleted</c> with <c>permanent</c>, D40). Only people a directory round once listed: a copy made from a sign-in alone is
    /// never taken away by a listing that did not include it.
    /// </summary>
    private async Task<int> MarkAbsentAsync(Guid tenantId, HashSet<Guid> listed, CancellationToken ct)
    {
        var gone = await db.Users.IgnoreQueryFilters()
            .Where(u => u.TenantId == tenantId && u.BlueIdSub != null && u.BlueIdListed && u.DeletedAt == null && !listed.Contains(u.Id))
            .Select(u => u.Id).ToListAsync(ct);
        var count = await SetAsideAsync(tenantId, gone, ct);
        if (count > 0)
        {
            log.LogInformation("BlueID tenant {TenantId}: {Count} people no longer listed in a full round, treated as deleted (data kept)", tenantId, count);
        }

        return count;
    }

    /// <summary>So many people are asked about one by one in a round; the others wait for the next.</summary>
    private const int MaxNeverListed = 50;

    /// <summary>
    /// People of the copy no round has listed: someone made and deleted at BlueID between two rounds (this service was stopped, or it took
    /// a minute) came with <c>user.created</c>, and the delta has nothing to say about them. They stayed active for ever and kept their
    /// address from the next person who got it (BUG-1046). BlueID is asked about each: only its <c>user_not_found</c> (contract 8.1) sets
    /// one aside, any other failure leaves them as they are. Returns how many were set aside.
    /// </summary>
    private async Task<int> CheckNeverListedAsync(string tid, Guid tenantId, BlueIdSyncState state, HashSet<Guid> listed, Func<JsonElement, Task> apply,
        CancellationToken ct)
    {
        var people = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.TenantId == tenantId && u.BlueIdSub != null && !u.BlueIdListed && u.DeletedAt == null && u.Status == UserStatus.Active && !listed.Contains(u.Id))
            .OrderBy(u => u.CreatedAt).ThenBy(u => u.Id).Select(u => new { u.Id, Sub = u.BlueIdSub! }).Take(MaxNeverListed).ToListAsync(ct);
        var gone = new List<Guid>();
        var failed = new List<JsonElement>();
        var errors = 0;
        foreach (var person in people)
        {
            try
            {
                using var answer = await GetAsync(await TenantTokenAsync(tid, ct), "/directory/v1/users/" + Uri.EscapeDataString(person.Sub), ct);
                var item = Data(answer.RootElement);
                if (Str(item, "id") == person.Sub && !await TryAsync(state, item, failed, apply, ct))
                {
                    failed.Add(item.Clone());
                }
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound && e.Message.Contains("\"user_not_found\"", StringComparison.Ordinal))
            {
                gone.Add(person.Id);
            }
            catch (Exception e) when (e is HttpRequestException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                log.LogWarning(e, "BlueID could not say whether user {Sub} still exists; the next round asks again", person.Sub);
                if (++errors == 3)
                {
                    break; // BlueID is away
                }
            }
        }

        var count = await SetAsideAsync(tenantId, gone, ct);
        if (count > 0)
        {
            log.LogInformation("BlueID tenant {TenantId}: {Count} people deleted before a round listed them, treated as deleted (data kept)", tenantId, count);
        }

        return count;
    }

    /// <summary>Treats these people of the copy as deleted, keeping their data (R11, D52); returns how many were still live.</summary>
    private async Task<int> SetAsideAsync(Guid tenantId, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var gone = await db.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenantId && ids.Contains(u.Id) && u.DeletedAt == null)
            .Select(u => u.Id).ToListAsync(ct);
        if (gone.Count == 0)
        {
            return 0;
        }

        var now = DateTimeOffset.UtcNow;
        await db.Users.IgnoreQueryFilters().Where(u => gone.Contains(u.Id))
            .ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, UserStatus.Suspended)
                .SetProperty(v => v.SecurityStamp, Guid.NewGuid().ToString("N"))
                .SetProperty(v => v.DeletedAt, now)
                .SetProperty(v => v.BlueIdAbsentSince, now), ct);
        foreach (var id in gone)
        {
            mirror.Forget(id); // the copy changed: if BlueID lists them again, the mirror must look at it, not at what it remembered
            await sessions.InvalidateUserAsync(id);
        }

        return gone.Count;
    }

    private async Task<Applied> ApplyAsync(string tid, Guid tenantId, BlueIdSyncState state, JsonElement u, CancellationToken ct)
    {
        var sub = u.GetProperty("id").GetString()!;
        var userId = BlueIdKeys.Of(sub);
        if (u.TryGetProperty("@removed", out var removed))
        {
            var hard = Str(removed, "reason") == "hardDeleted";
            var changed = await db.Users.IgnoreQueryFilters().Where(x => x.Id == userId && x.TenantId == tenantId && x.DeletedAt == null)
                .ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, UserStatus.Suspended)
                    .SetProperty(v => v.SecurityStamp, Guid.NewGuid().ToString("N"))
                    .SetProperty(v => v.DeletedAt, v => hard ? DateTimeOffset.UtcNow : v.DeletedAt), ct);
            if (changed > 0)
            {
                await sessions.InvalidateUserAsync(userId);
            }

            await mirror.DisableResourceAsync(sub, ct); // a shared mailbox or room that went at BlueID
            return Applied.Removed;
        }

        if (Str(u, "accountType") is "GUEST")
        {
            // A guest's mail is their home address, which belongs to their home organisation (contract 4.1): no copy here (D52). A copy
            // made before D52 is set aside like an absent person (address free, data kept).
            await SetAsideAsync(tenantId, [userId], ct);
            return Applied.Skipped;
        }

        var email = Str(u, "mail") ?? Str(u, "userPrincipalName");
        if (email is null)
        {
            return Applied.Skipped;
        }

        var enabled = Str(u, "status") is null or "ACTIVE" && (!u.TryGetProperty("accountEnabled", out var on) || on.ValueKind != JsonValueKind.False);
        if (Str(u, "accountType") is "RESOURCE")
        {
            // Shared mailboxes and rooms (contract 1.19 sections 8.6, 13).
            var hasResource = u.TryGetProperty("resource", out var r) && r.ValueKind == JsonValueKind.Object;
            var kind = hasResource ? Str(r, "kind") : null;
            int? capacity = hasResource && r.TryGetProperty("capacity", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : null;
            var location = hasResource ? Str(r, "location") : null;
            if (kind != "SHARED_MAILBOX")
            {
                // A copy made as a person (BUG-1045) hides the room and stays in the address book; a shared mailbox takes its copy over itself.
                await SetAsideAsync(tenantId, [userId], ct);
            }

            return kind is not null && await mirror.EnsureResourceAsync(tid, sub, kind, email, Str(u, "displayName") ?? email, capacity, location, enabled, ct,
                       Str(u, "managerId"))
                ? Applied.Person
                : Applied.Skipped;
        }

        var licensed = u.TryGetProperty("licenses", out var lic) && lic.ValueKind == JsonValueKind.Array
            && lic.EnumerateArray().Any(l => l.ValueKind == JsonValueKind.String && BlueIdDirectoryMirror.MailLicenses.Contains(l.GetString()));
        await mirror.EnsureUserAsync(new BlueIdPerson(sub, tid, email, Str(u, "displayName") ?? email, Str(u, "locale"), Str(u, "timeZone"), licensed), ct);

        var user = await db.Users.IgnoreQueryFilters().FirstAsync(x => x.Id == userId, ct);
        if (!user.BlueIdListed)
        {
            // Groups that named them before they were in the copy (a guest who became a member) name them again only in a full round.
            state.GroupsDeltaToken = null; // saved with the person
        }

        user.BlueIdListed = true;
        Guid? unit = Str(u, "orgUnitId") is { } ou ? BlueIdKeys.Of(ou) : null;
        if (unit is { } x && !await db.OrgUnits.IgnoreQueryFilters().AnyAsync(o => o.Id == x && o.TenantId == tenantId && o.DeletedAt == null, ct))
        {
            unit = null;
        }

        var unitChanged = user.OrgUnitId != unit;
        user.OrgUnitId = unit;
        user.ManagerSub = Str(u, "managerId") is { Length: > 0 and <= 200 } manager ? manager : null;
        var active = enabled;
        var revoke = false;
        if (active && user.Status != UserStatus.Active)
        {
            user.Status = UserStatus.Active;
        }
        else if (!active && user.Status == UserStatus.Active)
        {
            user.Status = UserStatus.Suspended;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            revoke = true;
        }

        await SyncAliasesAsync(tenantId, userId, email, u, ct);
        // One transaction: a move stored without its holds was never seen as a move again, and the mail stayed unprotected (BUG-521).
        await using var tx = unitChanged && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.SaveChangesAsync(ct);
        if (unitChanged)
        {
            // Org-unit legal holds follow the person (docs/00 D22).
            var boxes = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == tenantId && m.OwnerId == userId && m.DeletedAt == null)
                .Select(m => m.Id).ToListAsync(ct);
            await store.RecomputeHoldCountsAsync(tenantId, boxes, ct);
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }
        }

        // The licence decides whether the mailbox may be used (docs/13 3.4); the mail stays either way.
        var mailbox = db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == tenantId && m.OwnerId == userId && m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null);
        if (licensed)
        {
            await mailbox.Where(m => m.LockedAt != null && m.LockReason == BlueIdMailEvents.LicenseRemoved)
                .ExecuteUpdateAsync(x => x.SetProperty(m => m.LockedAt, (DateTimeOffset?)null).SetProperty(m => m.LockReason, (string?)null), ct);
        }
        else if (await mailbox.Where(m => m.LockedAt == null)
                     .ExecuteUpdateAsync(x => x.SetProperty(m => m.LockedAt, DateTimeOffset.UtcNow).SetProperty(m => m.LockReason, BlueIdMailEvents.LicenseRemoved), ct) > 0)
        {
            revoke = true;
        }

        if (revoke)
        {
            await sessions.InvalidateUserAsync(userId);
        }

        return Applied.Person;
    }

    /// <summary>BlueID's alias addresses of the person (contract 8.3 <c>addresses</c>) become the copy's aliases; others go.</summary>
    private async Task SyncAliasesAsync(Guid tenantId, Guid userId, string primary, JsonElement u, CancellationToken ct)
    {
        if (!u.TryGetProperty("addresses", out var addrs) || addrs.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var wanted = addrs.EnumerateArray().Where(a => Str(a, "type") == "ALIAS").Select(a => Str(a, "address")?.Trim().ToLowerInvariant())
            .OfType<string>().Where(a => a != primary.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var current = await db.UserAliases.IgnoreQueryFilters().Where(a => a.UserId == userId && a.DeletedAt == null).ToListAsync(ct);
        foreach (var gone in current.Where(a => !wanted.Contains(a.Email)))
        {
            gone.DeletedAt = DateTimeOffset.UtcNow;
        }

        foreach (var add in wanted.Where(w => current.All(a => a.Email != w)))
        {
            db.UserAliases.Add(new UserAlias { TenantId = tenantId, UserId = userId, Email = add, CanSendAs = true });
        }
    }

    private async Task SyncDomainsAsync(Guid tenantId, string token, CancellationToken ct)
    {
        using var doc = await GetAsync(token, "/directory/v1/domains", ct);
        var data = Data(doc.RootElement);
        var listed = Items(data).Where(d => !d.TryGetProperty("verified", out var v) || v.ValueKind != JsonValueKind.False)
            .Select(d => (Name: Str(d, "name")!.ToLowerInvariant(), Email: BlueIdDirectoryMirror.MailService(d))).ToList();
        var verified = listed.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, email) in listed)
        {
            await mirror.EnsureDomainAsync(tenantId, name, DateTimeOffset.UtcNow, email, changed: false, ct);
        }

        // Only domains that came from BlueID go when BlueID no longer lists them.
        var ours = await db.Domains.IgnoreQueryFilters()
            .Where(d => d.TenantId == tenantId && d.DeletedAt == null && d.VerificationToken == BlueIdDirectoryMirror.BlueIdVerified && d.AliasOfDomainId == null)
            .Select(d => d.Domain).ToListAsync(ct);
        foreach (var gone in ours.Where(d => !verified.Contains(d)))
        {
            await mirror.RemoveDomainAsync(tenantId, gone, ct);
        }
    }

    /// <summary>Contract 3.4: client credentials for <c>{issuer}/directory</c> with <c>tenant=&lt;tid&gt;</c>, cached until shortly before expiry.</summary>
    private async Task<string> TenantTokenAsync(string tid, CancellationToken ct)
    {
        if (cache.TryGetValue(("bid-dir-token", tid), out string? cached) && cached is not null)
        {
            return cached;
        }

        var endpoint = await TokenEndpointAsync(ct);
        using var client = http.CreateClient(BlueIdDefaults.HttpClient);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = options.Value.ClientId ?? settings.ClientId,
            ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = BlueIdTokenClient.CreateAssertion(options.Value, settings.Issuer),
            ["resource"] = Base + Directory,
            ["scope"] = "directory.read.all directory.delta",
            ["tenant"] = tid,
        });
        using var response = await client.PostAsync(endpoint, body, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"BlueID token for tenant {tid}: {(int)response.StatusCode} {Trim(text)}", null, response.StatusCode);
        }

        using var json = JsonDocument.Parse(text);
        var token = json.RootElement.GetProperty("access_token").GetString()!;
        var seconds = json.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 300;
        cache.Set(("bid-dir-token", tid), token, TimeSpan.FromSeconds(Math.Max(30, seconds - 60)));
        return token;
    }

    private async Task<string> TokenEndpointAsync(CancellationToken ct)
    {
        if (cache.TryGetValue("bid-token-endpoint", out string? endpoint) && endpoint is not null)
        {
            return endpoint;
        }

        using var doc = await GetAsync(null, "/.well-known/openid-configuration", ct);
        endpoint = doc.RootElement.GetProperty("token_endpoint").GetString()!;
        cache.Set("bid-token-endpoint", endpoint, TimeSpan.FromHours(1));
        return endpoint;
    }

    private async Task<JsonDocument> GetAsync(string? token, string path, CancellationToken ct)
    {
        using var client = http.CreateClient(BlueIdDefaults.HttpClient);
        using var request = new HttpRequestMessage(HttpMethod.Get, Base + path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await client.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"BlueID {path}: {(int)response.StatusCode} {Trim(text)}", null, response.StatusCode);
        }

        return JsonDocument.Parse(text);
    }

    private async Task RecordErrorAsync(string tid, string error, CancellationToken ct)
    {
        var tenantId = BlueIdKeys.Of(tid);
        db.ChangeTracker.Clear();
        await db.BlueIdSyncStates.IgnoreQueryFilters().Where(s => s.TenantId == tenantId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastError, Trim(error)), ct);
    }

    /// <summary>The rows of a list answer: <c>data</c> itself when it is an array, otherwise its <c>items</c> (contract 8.2).</summary>
    private static IEnumerable<JsonElement> Items(JsonElement data) =>
        data.ValueKind == JsonValueKind.Array ? data.EnumerateArray()
        : data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray()
        : throw new JsonException("Unexpected BlueID list answer: " + Trim(data.GetRawText()));

    /// <summary>BlueID's own APIs answer { success, data } (contract 8.1); discovery and lists may be bare.</summary>
    private static JsonElement Data(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) && d.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? d : root;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static string Trim(string s) => TextCut.At(s, 300);
}
