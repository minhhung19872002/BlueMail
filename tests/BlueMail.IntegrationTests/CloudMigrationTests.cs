using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.Calendar;
using BlueMail.Application.Features.Migration.Cloud;
using BlueMail.Domain.Compliance;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Migration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>
/// Moving an organisation from Microsoft 365 and Google Workspace (docs/00 D45, BlueAdmin P-MAIL-13). The sources are fakes of
/// Microsoft Graph v1.0, the Microsoft identity platform, Google's token endpoint, Gmail, Calendar and People APIs answering
/// with the documented JSON shapes; a real tenant is checked once the product owner has created read-only applications.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class CloudMigrationTests(StackFixture stack)
{
    private async Task<HttpClient> Admin() => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword));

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

    private async Task<(Guid Tenant, Guid User, Guid Mailbox)> NewTarget(string prefix)
    {
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.TenantId).SingleAsync());
        var email = $"{prefix}-{Guid.NewGuid().ToString("N")[..8]}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user).Select(m => m.Id).SingleAsync());
        return (tenant, user, mailbox);
    }

    private static async Task<JsonElement> WaitBatch(HttpClient api, Guid id)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var batch = await Data(await api.GetAsync($"/api/v1/admin/migration/batches/{id}"));
            var status = batch.GetProperty("batch").GetProperty("status").GetString();
            if (status is not ("RUNNING" or "NOT_STARTED"))
            {
                return batch;
            }

            watch.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(3), $"batch {id} is {status}");
            await Task.Delay(300);
        }
    }

    private static string Mime(string id, string subject, string extra = "") =>
        $"From: Khách <khach@contoso.test>\r\nTo: anna@contoso.test\r\nSubject: {subject}\r\nMessage-ID: <{id}@contoso.test>\r\nDate: Mon, 07 Dec 2026 09:00:00 +0700\r\n{extra}MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nNội dung {subject}\r\n";

    /// <summary>
    /// Microsoft Graph and the identity platform as documented: client credentials token, users, well-known and nested mail
    /// folders, paged messages (one page throttled once with Retry-After), MIME at /$value, events with a series whose
    /// occurrences are changed and removed, contacts and contact folders, inbox rules. Every request must carry the token.
    /// </summary>
    private sealed class FakeGraph : HttpMessageHandler
    {
        public const string Directory = "8d3b2c1a-0000-4000-8000-0000000000aa";
        public const string App = "4c6f1d2e-0000-4000-8000-0000000000bb";
        public const string Secret = "graph-app-secret";
        public string Tag { get; } = Guid.NewGuid().ToString("N")[..8];
        public List<string> Requests { get; } = [];
        public Dictionary<string, string> Mail { get; } = [];
        public List<object> Inbox2 { get; } = [];
        public string EventChangeKey { get; set; } = "ck1";
        public string EventSubject { get; set; } = "Họp dự án";
        public string ContactChangeKey { get; set; } = "c1v1";

        /// <summary>Runs before a token is answered; its result is the answer instead, unless null.</summary>
        public Func<Task<HttpResponseMessage?>>? OnToken { get; set; }

        private bool _throttled;

        private static HttpResponseMessage Json(object o, HttpStatusCode s = HttpStatusCode.OK) => new(s) { Content = JsonContent.Create(o) };

        private static object Msg(string id, bool read, bool flagged = false, string[]? categories = null) => new
        {
            id, isRead = read, flag = new { flagStatus = flagged ? "flagged" : "notFlagged" }, receivedDateTime = "2026-11-01T02:00:00Z", isDraft = false,
            categories = categories ?? [],
        };

        /// <summary>Messages whose content the server fails at, every time.</summary>
        public HashSet<string> Broken { get; } = [];

        /// <summary>The calendar's events as this JSON instead of the usual ones.</summary>
        public string? RawEvents { get; set; }

        /// <summary>Graph's $filter=receivedDateTime ge …: the listed messages received at or after that moment.</summary>
        private static object[] Since(Uri uri, params object[] items)
        {
            var filter = System.Web.HttpUtility.ParseQueryString(uri.Query)["$filter"];
            if (filter is null)
            {
                return items;
            }

            filter.Should().StartWith("receivedDateTime ge ");
            var since = DateTimeOffset.Parse(filter["receivedDateTime ge ".Length..], System.Globalization.CultureInfo.InvariantCulture);
            return items.Where(i => DateTimeOffset.Parse((string)i.GetType().GetProperty("receivedDateTime")!.GetValue(i)!, System.Globalization.CultureInfo.InvariantCulture) >= since)
                .ToArray();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (request.Method == HttpMethod.Post && path == $"/{Directory}/oauth2/v2.0/token")
            {
                var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                Requests.Add($"token {form["scope"]}");
                if (OnToken is { } first && await first() is { } answer)
                {
                    return answer;
                }

                return form["client_secret"] == Secret && form["client_id"] == App && form["scope"] == CloudHttp.GraphScope
                    ? Json(new { token_type = "Bearer", expires_in = 3599, access_token = "graph-token" })
                    : Json(new { error = "invalid_client" }, HttpStatusCode.Unauthorized);
            }

            request.Method.Should().Be(HttpMethod.Get, "a migration never writes to the source");
            uri.Host.Should().Be("graph.microsoft.com");
            Requests.Add(path + uri.Query);
            if (request.Headers.Authorization?.Parameter != "graph-token")
            {
                return Json(new { error = new { code = "InvalidAuthenticationToken" } }, HttpStatusCode.Unauthorized);
            }

            const string u = "/v1.0/users/anna@contoso.test";
            if (path.StartsWith("/v1.0/users/ghost@contoso.test", StringComparison.Ordinal))
            {
                return Json(new { error = new { code = "Request_ResourceNotFound" } }, HttpStatusCode.NotFound);
            }

            switch (path)
            {
                case "/v1.0/users":
                    return Json(new { value = new[] { new { id = "u1" } } });
                case u:
                    return Json(new { id = "u1", userPrincipalName = "anna@contoso.test" });
                case u + "/mailFolders/inbox": return Json(new { id = "fi" });
                case u + "/calendar": return Json(new { id = "cal1", name = "Calendar" });
                case u + "/mailFolders/sentitems": return Json(new { id = "fs" });
                case u + "/mailFolders/drafts": return Json(new { id = "fd" });
                case u + "/mailFolders/deleteditems": return Json(new { id = "ft" });
                case u + "/mailFolders/junkemail": return Json(new { id = "fj" });
                case u + "/mailFolders/archive": return Json(new { id = "fa" });
                case u + "/mailFolders/outbox": return Json(new { id = "fo" });
                case u + "/mailFolders":
                    return Json(new
                    {
                        value = new object[]
                        {
                            new { id = "fi", displayName = "Inbox", childFolderCount = 0 }, new { id = "fs", displayName = "Sent Items", childFolderCount = 0 },
                            new { id = "fd", displayName = "Drafts", childFolderCount = 0 }, new { id = "ft", displayName = "Deleted Items", childFolderCount = 1 },
                            new { id = "fj", displayName = "Junk Email", childFolderCount = 0 }, new { id = "fa", displayName = "Archive", childFolderCount = 0 },
                            new { id = "fo", displayName = "Outbox", childFolderCount = 0 }, new { id = "fp", displayName = "Dự án", childFolderCount = 1 },
                            new { id = "fh", displayName = "Hidden", childFolderCount = 0, isHidden = true },
                        },
                    });
                case u + "/mailFolders/fp/childFolders":
                    return Json(new { value = new[] { new { id = "fq", displayName = "Q4", childFolderCount = 0 } } });
                case u + "/mailFolders/ft/childFolders":
                    return Json(new { value = new[] { new { id = "fx", displayName = "Dự án cũ", childFolderCount = 0 } } });
                case u + "/mailFolders/fx/messages":
                    return Json(new { value = Mail.ContainsKey("m8") ? Since(uri, Msg("m8", read: true)) : [] });
                case u + "/mailFolders/fi/messages" when !uri.Query.Contains("page=2", StringComparison.Ordinal):
                    return Json(new Dictionary<string, object>
                    {
                        ["value"] = Since(uri, Msg("m1", read: true, flagged: true, categories: ["Khách hàng " + Tag, " "])),
                        // Like Graph, the next link keeps the query (and so the filter).
                        ["@odata.nextLink"] = "https://graph.microsoft.com/v1.0/users/anna@contoso.test/mailFolders/fi/messages" + uri.Query + "&page=2",
                    });
                case u + "/mailFolders/fi/messages":
                    return Json(new { value = Since(uri, [Msg("m2", read: false), .. Inbox2]) });
                case u + "/mailFolders/fs/messages":
                    if (!_throttled)
                    {
                        _throttled = true;
                        var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                        busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                        return busy;
                    }

                    return Json(new { value = Since(uri, Msg("m4", read: true)) });
                case u + "/mailFolders/fq/messages":
                    return Json(new { value = Since(uri, Msg("m3", read: true), Msg("m5", read: false)) });
                case u + "/mailFolders/fo/messages":
                    return Json(new { value = Since(uri, Msg("m6", read: true)) });
                case u + "/mailFolders/fd/messages" or u + "/mailFolders/ft/messages" or u + "/mailFolders/fj/messages" or u + "/mailFolders/fa/messages"
                    or u + "/mailFolders/fp/messages":
                    return Json(new { value = Array.Empty<object>() });
                case u + "/outlook/masterCategories":
                    return Json(new
                    {
                        value = new[]
                        {
                            new { displayName = "Không màu", color = "none" },
                            new { displayName = "Dự án X", color = "preset4" },
                        },
                    });
                case u + "/calendar/events" when RawEvents is { } raw:
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"value\":[" + raw + "]}", Encoding.UTF8, "application/json") };
                case u + "/calendar/events":
                    return Json(new
                    {
                        value = new object[]
                        {
                            new
                            {
                                id = "e1", iCalUId = "uid-e1-" + Tag, changeKey = EventChangeKey, type = "singleInstance", subject = EventSubject,
                                body = new { contentType = "text", content = "Chuẩn bị số liệu" }, location = new { displayName = "Phòng 2" },
                                start = new { dateTime = "2026-12-10T02:00:00.0000000", timeZone = "UTC" }, end = new { dateTime = "2026-12-10T03:00:00.0000000", timeZone = "UTC" },
                                isAllDay = false, originalStartTimeZone = "SE Asia Standard Time", isOrganizer = false, isCancelled = false, showAs = "tentative",
                                sensitivity = "private", isReminderOn = true, reminderMinutesBeforeStart = 20,
                                organizer = new { emailAddress = new { name = "Sếp", address = "boss@contoso.test" } },
                                responseStatus = new { response = "tentativelyAccepted" },
                                attendees = new[] { new { type = "required", status = new { response = "accepted" }, emailAddress = new { name = "Bình", address = "binh@contoso.test" } } },
                            },
                            new
                            {
                                id = "e2", iCalUId = "uid-e2-" + Tag, changeKey = "s1", type = "seriesMaster", subject = "Giao ban",
                                start = new { dateTime = "2026-12-07T02:00:00.0000000", timeZone = "UTC" }, end = new { dateTime = "2026-12-07T02:30:00.0000000", timeZone = "UTC" },
                                isAllDay = false, originalStartTimeZone = "SE Asia Standard Time", isOrganizer = true, showAs = "busy", isReminderOn = false,
                                categories = new[] { "Không màu", "Dự án X" },
                                organizer = new { emailAddress = new { name = "Anna", address = "anna@contoso.test" } },
                                recurrence = new
                                {
                                    pattern = new { type = "weekly", interval = 1, daysOfWeek = new[] { "monday" }, firstDayOfWeek = "monday" },
                                    range = new { type = "numbered", numberOfOccurrences = 4, recurrenceTimeZone = "SE Asia Standard Time", startDate = "2026-12-07" },
                                },
                            },
                            new
                            {
                                id = "e3", iCalUId = "uid-e3-" + Tag, changeKey = "a1", type = "singleInstance", subject = "Nghỉ phép", isAllDay = true,
                                start = new { dateTime = "2026-12-24T00:00:00.0000000", timeZone = "UTC" }, end = new { dateTime = "2026-12-26T00:00:00.0000000", timeZone = "UTC" },
                                originalStartTimeZone = "SE Asia Standard Time", isOrganizer = true, showAs = "oof",
                            },
                        },
                    });
                case "/v1.0/users/anna@contoso.test/events/long/instances":
                    // Every day at 02:00 UTC since 2020; 16 December 2026 was moved to 05:00, the 17th was cancelled.
                    var asked = System.Web.HttpUtility.ParseQueryString(uri.Query);
                    var (first, last) = (DateTimeOffset.Parse(asked["startDateTime"]!, System.Globalization.CultureInfo.InvariantCulture),
                        DateTimeOffset.Parse(asked["endDateTime"]!, System.Globalization.CultureInfo.InvariantCulture));
                    var began = new DateTimeOffset(2020, 1, 6, 2, 0, 0, TimeSpan.Zero);
                    return Json(new
                    {
                        value = Enumerable.Range(0, 366 * 12).Select(d => began.AddDays(d)).Where(t => t >= first && t < last && t.Date != new DateTime(2026, 12, 17)).Select(t =>
                        {
                            var moved = t.Date == new DateTime(2026, 12, 16);
                            var at = moved ? t.AddHours(3) : t;
                            return new
                            {
                                id = "long-" + t.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture), type = moved ? "exception" : "occurrence",
                                iCalUId = "uid-long-" + Tag, originalStart = t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
                                subject = moved ? "Moved" : "Daily",
                                start = new { dateTime = at.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), timeZone = "UTC" },
                                end = new { dateTime = at.AddMinutes(30).ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), timeZone = "UTC" },
                            };
                        }).ToArray(),
                    });
                case "/v1.0/users/anna@contoso.test/events/e2/instances":
                    object Instance(string type, string original, string start, string end, string subject) => new
                    {
                        id = "e2-" + original, type, seriesMasterId = "e2", originalStart = original, subject, iCalUId = "uid-e2-" + Tag,
                        start = new { dateTime = start, timeZone = "UTC" }, end = new { dateTime = end, timeZone = "UTC" }, showAs = "busy",
                    };
                    return Json(new
                    {
                        value = new[]
                        {
                            Instance("occurrence", "2026-12-07T02:00:00Z", "2026-12-07T02:00:00.0000000", "2026-12-07T02:30:00.0000000", "Giao ban"),
                            Instance("exception", "2026-12-14T02:00:00Z", "2026-12-14T03:00:00.0000000", "2026-12-14T03:30:00.0000000", "Giao ban (dời giờ)"),
                            // 21 December was cancelled: Graph gives no instance for it.
                            Instance("occurrence", "2026-12-28T02:00:00Z", "2026-12-28T02:00:00.0000000", "2026-12-28T02:30:00.0000000", "Giao ban"),
                        },
                    });
                case u + "/contacts":
                    return Json(new
                    {
                        value = new[]
                        {
                            new
                            {
                                id = "c1", changeKey = ContactChangeKey, displayName = "Nguyễn Văn Khách", givenName = "Khách", surname = "Nguyễn",
                                emailAddresses = new[] { new { name = "Khách", address = $"khach-{Tag}@contoso.test" } }, mobilePhone = "+84 90 000 0001",
                                businessPhones = new[] { "+84 24 0000 0002" }, companyName = "Contoso", jobTitle = "Giám đốc", birthday = "1980-05-17T00:00:00Z",
                                businessAddress = new { street = "1 Tràng Tiền", city = "Hà Nội", countryOrRegion = "Việt Nam" },
                                categories = new[] { "VIP " + Tag, "Đối tác " + Tag },
                            },
                        },
                    });
                case u + "/contactFolders":
                    return Json(new { value = new[] { new { id = "cf1", displayName = "Đối tác " + Tag } } });
                case u + "/contactFolders/cf1/childFolders":
                    return Json(new { value = new[] { new { id = "cf2", displayName = "Miền Nam " + Tag } } });
                case u + "/contactFolders/cf2/childFolders":
                    return Json(new { value = Array.Empty<object>() });
                case u + "/contactFolders/cf2/contacts":
                    return Json(new { value = new[] { new { id = "c3", changeKey = "c3v1", displayName = "Võ Thư Mục Con" } } });
                case u + "/calendars":
                    object Calendar(string name, bool main, bool canEdit, string owner) => new { id = name, name, isDefaultCalendar = main, canEdit, owner = new { address = owner } };
                    return Json(new
                    {
                        value = new[]
                        {
                            Calendar("Calendar", true, true, "anna@contoso.test"), Calendar("Lịch dự án", false, true, "anna@contoso.test"),
                            Calendar("Ngày lễ", false, false, "anna@contoso.test"), Calendar("Lịch của sếp", false, true, "boss@contoso.test"),
                        },
                    });
                case u + "/contactFolders/cf1/contacts":
                    return Json(new
                    {
                        value = new[] { new { id = "c2", changeKey = "c2v1", displayName = "Trần Đối Tác", emailAddresses = new[] { new { address = $"doitac-{Tag}@fabrikam.test" } } } },
                    });
                case u + "/mailFolders/inbox/messageRules":
                    return Json(new
                    {
                        value = new object[]
                        {
                            new
                            {
                                id = "r1", displayName = "Dự án Q4", sequence = 1, isEnabled = true, hasError = false,
                                conditions = new { fromAddresses = new[] { new { emailAddress = new { address = "pm@contoso.test" } } } },
                                actions = new { moveToFolder = "fq", stopProcessingRules = true },
                            },
                            new
                            {
                                id = "r2", displayName = "Lời mời họp", sequence = 2, isEnabled = true,
                                conditions = new { isMeetingRequest = true }, actions = new { markAsRead = true },
                            },
                        },
                    });
            }

            if (path.StartsWith("/v1.0/users/anna@contoso.test/messages/", StringComparison.Ordinal) && path.EndsWith("/$value", StringComparison.Ordinal))
            {
                var id = path.Split('/')[^2];
                if (Broken.Contains(id))
                {
                    return Json(new { error = new { code = "ErrorInternalServerError" } }, HttpStatusCode.InternalServerError);
                }

                return Mail.TryGetValue(id, out var mime)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(mime)) }
                    : Json(new { error = new { code = "ErrorItemNotFound" } }, HttpStatusCode.NotFound);
            }

            return Json(new { error = new { code = "UnknownPath", message = path } }, HttpStatusCode.BadRequest);
        }
    }

    [Theory]
    [InlineData("/api/v1/admin/migration/batches", """{"name":"x","connectionId":"00000000-0000-0000-0000-000000000001","workloads":[null],"users":[{"source":"a@b.test","target":"c@d.test"}]}""")]
    [InlineData("/api/v1/calendar/events/00000000-0000-0000-0000-000000000001/forward", """{"addresses":["a@b.test",null]}""")]
    [InlineData("/api/v1/smime/recipients", """{"addresses":[null]}""")]
    [InlineData("/api/v1/mail/drafts", """{"state":{"to":[null],"cc":[],"bcc":[],"subject":"x","html":"","attachments":[],"mode":"new"}}""")]
    [InlineData("/api/v1/contacts", """{"displayName":"x","emails":[null],"phones":[]}""")]
    [InlineData("/api/v1/calendar/events", """{"summary":"x","start":"2027-01-05T02:00:00Z","end":"2027-01-05T03:00:00Z","timeZone":"UTC","attendees":[null]}""")]
    public async Task A_null_inside_a_list_is_a_malformed_request(string path, string body)
    {
        using var admin = await Admin();
        var r = await admin.PostAsync(path, new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest, await r.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("to")]
    [InlineData("cc")]
    [InlineData("bcc")]
    [InlineData("attachments")]
    [InlineData("references")]
    [InlineData("driveLinks")]
    public async Task A_draft_without_one_of_its_lists_is_saved(string list)
    {
        using var api = await Admin();
        var r = await api.PostAsync("/api/v1/mail/drafts", new StringContent("{\"state\":{\"subject\":\"x\",\"html\":\"\",\"" + list + "\":null}}", System.Text.Encoding.UTF8, "application/json"));
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Rules_beyond_the_most_a_mailbox_may_have_are_not_added()
    {
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var graph = new FakeGraph();
        http.Handler = graph;
        try
        {
            using var admin = await Admin();
            var (_, target, mailbox) = await NewTarget("full");
            var email = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.PrimaryEmail).SingleAsync());
            await Db(async db =>
            {
                var tenant = await db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.TenantId).SingleAsync();
                db.Filters.AddRange(Enumerable.Range(1, Application.Features.Rules.FilterRules.MaxFilters).Select(i => new Domain.Mail.MailFilter
                {
                    Id = Guid.NewGuid(), TenantId = tenant, UserId = target, MailboxId = mailbox, SortOrder = i, Criteria = "from:a" + i, Actions = "{}",
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                }));
                return await db.SaveChangesAsync();
            });
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
            {
                kind = "M365", name = "Full " + graph.Tag, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = FakeGraph.Secret,
                secretExpiresAt = "2027-12-01T00:00:00Z",
            }));
            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = conn.GetProperty("id").GetGuid(), name = "Full " + graph.Tag, workloads = new[] { "RULES" },
                users = new[] { new { source = "anna@contoso.test", target = email } },
            }));
            var done = await WaitBatch(admin, created.GetProperty("batch").GetProperty("id").GetGuid());
            var rules = done.GetProperty("users")[0].GetProperty("report").GetProperty("workloads").GetProperty("RULES");
            (rules.GetProperty("imported").GetInt32(), rules.GetProperty("skipped").GetInt32(), rules.GetProperty("failed").GetInt32()).Should().Be((0, 0, 2), done.ToString());
            (await Db(db => db.Filters.IgnoreQueryFilters().CountAsync(f => f.MailboxId == mailbox))).Should().Be(Application.Features.Rules.FilterRules.MaxFilters);
        }
        finally
        {
            http.Handler = null;
        }
    }

    [Fact]
    public async Task A_rule_whose_label_cannot_be_made_does_not_hide_mail()
    {
        // BUG-715: the rule came without its label and without a word, and took the mail out of the Inbox into no folder.
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var graph = new FakeGraph();
        http.Handler = graph;
        try
        {
            using var admin = await Admin();
            var (_, target, mailbox) = await NewTarget("labels");
            var person = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => new { u.PrimaryEmail, u.TenantId }).SingleAsync());
            await Db(async db =>
            {
                db.Labels.AddRange(Enumerable.Range(0, MailStore.PgMailStore.MaxLabels).Select(i => new Domain.Mail.Label
                {
                    TenantId = person.TenantId, MailboxId = mailbox, Name = "L" + i, UidValidity = i + 1, UidNext = 1,
                }));
                return await db.SaveChangesAsync();
            });
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
            {
                kind = "M365", name = "Labels " + graph.Tag, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = FakeGraph.Secret,
                secretExpiresAt = "2027-12-01T00:00:00Z",
            }));
            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = conn.GetProperty("id").GetGuid(), name = "Labels " + graph.Tag, workloads = new[] { "RULES" },
                users = new[] { new { source = "anna@contoso.test", target = person.PrimaryEmail } },
            }));
            var done = await WaitBatch(admin, created.GetProperty("batch").GetProperty("id").GetGuid());
            done.ToString().Should().Contain("too_many_labels").And.Contain("label_rule_off");
            (await Db(db => db.Filters.IgnoreQueryFilters().SingleAsync(f => f.MailboxId == mailbox))).IsEnabled.Should().BeFalse();

            // The same through a file of filters.
            using var api = stack.BlueIdClient(stack.BlueId.UserToken(target.ToString(), person.TenantId.ToString(), person.PrimaryEmail, licenses: ["mail.standard"]));
            const string xml = "<?xml version='1.0' encoding='UTF-8'?><feed xmlns='http://www.w3.org/2005/Atom' xmlns:apps='http://schemas.google.com/apps/2006'>"
                + "<entry><apps:property name='from' value='file@x.test'/><apps:property name='label' value='New one'/><apps:property name='shouldArchive' value='true'/></entry></feed>";
            using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(xml)), "file", "mailFilters.xml" } };
            var imported = await Data(await api.PostAsync("/api/v1/mail/filters/import", form));
            imported.GetProperty("problems").EnumerateArray().Select(p => p.GetProperty("code").GetString()).Should().Equal("too_many_labels", "label_rule_off");
            (await Db(db => db.Filters.IgnoreQueryFilters().SingleAsync(f => f.MailboxId == mailbox && f.Criteria.Contains("file@x.test")))).IsEnabled.Should().BeFalse();
        }
        finally
        {
            http.Handler = null;
        }
    }

    [Fact]
    public async Task A_daily_series_of_many_years_keeps_the_changes_of_today()
    {
        // BUG-711: only its first 1000 occurrences were compared, so a meeting moved this month came back at its old time.
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var graph = new FakeGraph();
        graph.RawEvents = $$"""
            {"id":"long","iCalUId":"uid-long-{{graph.Tag}}","changeKey":"k1","type":"seriesMaster","subject":"Daily","originalStartTimeZone":"SE Asia Standard Time","isOrganizer":true,
             "start":{"dateTime":"2020-01-06T02:00:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2020-01-06T02:30:00.0000000","timeZone":"UTC"},
             "recurrence":{"pattern":{"type":"daily","interval":1},"range":{"type":"noEnd","startDate":"2020-01-06","recurrenceTimeZone":"SE Asia Standard Time"} } }
            """;
        http.Handler = graph;
        try
        {
            using var admin = await Admin();
            var (_, target, _) = await NewTarget("longseries");
            var email = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.PrimaryEmail).SingleAsync());
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
            {
                kind = "M365", name = "Long " + graph.Tag, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = FakeGraph.Secret,
                secretExpiresAt = "2027-12-01T00:00:00Z",
            }));
            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = conn.GetProperty("id").GetGuid(), name = "Long " + graph.Tag, workloads = new[] { "CALENDAR" },
                users = new[] { new { source = "anna@contoso.test", target = email } },
            }));
            await WaitBatch(admin, created.GetProperty("batch").GetProperty("id").GetGuid());
            var items = await Db(db => db.CalendarItems.IgnoreQueryFilters().AsNoTracking().Where(e => e.UserId == target).ToListAsync());
            items.Single(e => e.RecurrenceRule != null).ExceptionDates.Select(d => d.ToUniversalTime()).Should().Equal(
                new DateTimeOffset(2026, 12, 16, 2, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 17, 2, 0, 0, TimeSpan.Zero));
            items.Single(e => e.RecurrenceRule == null).StartAt.Should().Be(new DateTimeOffset(2026, 12, 16, 5, 0, 0, TimeSpan.Zero));
        }
        finally
        {
            http.Handler = null;
        }
    }

    [Fact]
    public async Task An_event_that_cannot_be_read_does_not_keep_the_contacts_and_half_an_emoji_is_no_reason_to_stop()
    {
        // BUG-567: an unexpected answer in the calendar ended the job there: contacts, rules and signatures never moved, at every run.
        // A title cut in the middle of an emoji was enough.
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var graph = new FakeGraph { RawEvents = """
            {"id":"x0","iCalUId":"odd-0","subject":"Odd","organizer":"not an object",
             "start":{"dateTime":"2026-12-10T02:00:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2026-12-10T03:00:00.0000000","timeZone":"UTC"}}
            """ };
        http.Handler = graph;
        try
        {
            using var admin = await Admin();
            var (_, target, _) = await NewTarget("oddevent");
            var email = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.PrimaryEmail).SingleAsync());
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
            {
                kind = "M365", name = "Odd " + graph.Tag, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = FakeGraph.Secret,
                secretExpiresAt = "2027-12-01T00:00:00Z",
            }));
            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = conn.GetProperty("id").GetGuid(), name = "Odd " + graph.Tag, workloads = new[] { "CALENDAR", "CONTACTS" },
                users = new[] { new { source = "anna@contoso.test", target = email } },
            }));
            var batch = created.GetProperty("batch").GetProperty("id").GetGuid();
            var first = (await WaitBatch(admin, batch)).GetProperty("users")[0];
            JsonElement Of(JsonElement user, string workload) => user.GetProperty("report").GetProperty("workloads").GetProperty(workload);
            first.GetProperty("status").GetString().Should().Be("FAILED", "not everything moved");
            Of(first, "CALENDAR").GetProperty("error").GetString().Should().Be("import_failed");
            Of(first, "CONTACTS").GetProperty("imported").GetInt32().Should().Be(3);

            graph.RawEvents = """
                {"id":"x1","iCalUId":"odd-1","changeKey":"k1","type":"singleInstance","subject":"Party \ud83d","body":{"content":"a\u0000b"},
                 "start":{"dateTime":"2026-12-10T02:00:00.0000000","timeZone":"UTC"},"end":{"dateTime":"2026-12-10T03:00:00.0000000","timeZone":"UTC"},"isOrganizer":true}
                """;
            await Data(await admin.PostAsync($"/api/v1/admin/migration/batches/{batch}/run", null));
            var second = (await WaitBatch(admin, batch)).GetProperty("users")[0];
            Of(second, "CALENDAR").GetProperty("imported").GetInt32().Should().Be(1, second.ToString());
            (await Db(db => db.CalendarItems.IgnoreQueryFilters().Where(e => e.UserId == target).Select(e => e.Summary + "|" + e.Description).SingleAsync()))
                .Should().Be("Party \uFFFD|ab");
        }
        finally
        {
            http.Handler = null;
        }
    }

    [Fact]
    public async Task A_contact_that_is_not_stored_takes_its_group_from_nobody_else_and_comes_with_the_next_run()
    {
        // BUG-514: the group made for the failing contact was remembered though it was never stored; later contacts were put in it.
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var graph = new FakeGraph();
        var refuse = "refuse_" + Guid.NewGuid().ToString("N")[..12];
        http.Handler = graph;
        try
        {
            using var admin = await Admin();
            var (_, target, _) = await NewTarget("contacts");
            var email = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.PrimaryEmail).SingleAsync());
            await stack.SqlAsync($$"""
                CREATE FUNCTION contact.{{refuse}}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN
                  IF EXISTS (SELECT 1 FROM contact.contacts WHERE id = NEW.contact_id AND user_id = '{{target}}' AND org = 'Contoso')
                    AND EXISTS (SELECT 1 FROM contact.contact_group_members WHERE contact_id = NEW.contact_id) THEN RAISE EXCEPTION 'refused'; END IF;
                  RETURN NEW; END $f$;
                """
                + $"CREATE TRIGGER {refuse} BEFORE INSERT ON contact.contact_group_members FOR EACH ROW EXECUTE FUNCTION contact.{refuse}();");
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
            {
                kind = "M365", name = "Contacts " + graph.Tag, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = FakeGraph.Secret,
                secretExpiresAt = "2027-12-01T00:00:00Z",
            }));
            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = conn.GetProperty("id").GetGuid(), name = "Contacts " + graph.Tag, workloads = new[] { "CONTACTS" },
                users = new[] { new { source = "anna@contoso.test", target = email } },
            }));
            var batch = created.GetProperty("batch").GetProperty("id").GetGuid();
            (int, int) Counts(JsonElement done)
            {
                var c = done.GetProperty("users")[0].GetProperty("report").GetProperty("workloads").GetProperty("CONTACTS");
                return (c.GetProperty("imported").GetInt32(), c.GetProperty("failed").GetInt32());
            }

            // Who is in a group that exists.
            Task<List<string>> InGroups() => Db(db => (from m in db.ContactGroupMembers.IgnoreQueryFilters()
                                                       join g in db.ContactGroups.IgnoreQueryFilters() on m.GroupId equals g.Id
                                                       join c in db.Contacts.IgnoreQueryFilters() on m.ContactId equals c.Id
                                                       where g.UserId == target
                                                       select g.Name + ": " + c.DisplayName).ToListAsync());
            Counts(await WaitBatch(admin, batch)).Should().Be((2, 1), "each contact is counted once");
            (await InGroups()).Should().BeEquivalentTo([$"Đối tác {graph.Tag}: Trần Đối Tác", $"Miền Nam {graph.Tag}: Võ Thư Mục Con"]);

            await stack.SqlAsync($"DROP TRIGGER {refuse} ON contact.contact_group_members; DROP FUNCTION contact.{refuse}();");
            await Data(await admin.PostAsync($"/api/v1/admin/migration/batches/{batch}/run", null));
            Counts(await WaitBatch(admin, batch)).Should().Be((1, 0), "the one that failed comes now");
            (await InGroups()).Should().BeEquivalentTo([$"Đối tác {graph.Tag}: Trần Đối Tác", $"Đối tác {graph.Tag}: Nguyễn Văn Khách", $"VIP {graph.Tag}: Nguyễn Văn Khách", $"Miền Nam {graph.Tag}: Võ Thư Mục Con"]);
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER IF EXISTS {refuse} ON contact.contact_group_members; DROP FUNCTION IF EXISTS contact.{refuse}();");
            http.Handler = null;
        }
    }

    [Fact]
    public async Task A_microsoft_365_person_moves_with_mail_calendar_contacts_and_rules_and_a_second_run_takes_only_what_changed()
    {
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var graph = new FakeGraph();
        var t = graph.Tag;
        graph.Mail["m1"] = Mime("m1-" + t, "Thư một " + t);
        graph.Mail["m2"] = Mime("m2-" + t, "Thư hai " + t);
        graph.Mail["m3"] = Mime("m1-" + t, "Thư một " + t, "X-Copy: Q4\r\n"); // the same mail filed again in Q4 (other bytes, same Message-ID)
        graph.Mail["m4"] = Mime("m4-" + t, "Thư đã gửi " + t);
        graph.Mail["m5"] = Mime("m5-" + t, "Thư Q4 " + t);
        graph.Mail["m6"] = Mime("m6-" + t, "Thư chưa gửi " + t);
        graph.Mail["m8"] = Mime("m8-" + t, "Thư dự án cũ " + t); // in a folder deleted in Outlook (BUG-696)
        http.Handler = graph;
        http.MaxRetryDelay = TimeSpan.FromMilliseconds(50);
        try
        {
            using var admin = await Admin();
            var (_, target, mailbox) = await NewTarget("anna");
            var targetEmail = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.PrimaryEmail).SingleAsync());

            // The connection: the secret goes in, never out.
            (await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new { kind = "M365", name = "x", directoryId = "contoso.onmicrosoft.com", clientId = FakeGraph.App }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest, "the directory is a GUID (it becomes a path at Microsoft) and a secret is required");
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
            {
                kind = "M365", name = "Contoso " + t, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = FakeGraph.Secret,
                secretExpiresAt = "2027-12-01T00:00:00Z",
            }));
            var connId = conn.GetProperty("id").GetGuid();
            conn.GetProperty("hasSecret").GetBoolean().Should().BeTrue();
            conn.ToString().Should().NotContain(FakeGraph.Secret);

            var check = (await Data(await admin.PostAsJsonAsync($"/api/v1/admin/migration/connections/{connId}/check", new { testAddress = "anna@contoso.test" })))
                .GetProperty("check");
            check.GetProperty("signedIn").ValueKind.Should().Be(JsonValueKind.True, check.ToString());
            (check.GetProperty("signedIn").GetBoolean(), check.GetProperty("canReadUsers").GetBoolean(), check.GetProperty("canReadMail").GetBoolean(),
                check.GetProperty("canReadCalendar").GetBoolean(), check.GetProperty("canReadContacts").GetBoolean(), check.GetProperty("canReadRules").GetBoolean())
                .Should().Be((true, true, true, true, true, true));

            // People without a BlueMail mailbox here are refused before anything starts.
            (await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = connId, name = "Đợt 1", workloads = new[] { "MAIL" }, users = new[] { new { source = "anna@contoso.test", target = "nobody@bluemail.test" } },
            })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = connId, name = "Đợt 1 " + t, workloads = new[] { "MAIL", "CALENDAR", "CONTACTS", "RULES", "SIGNATURES" },
                users = new[] { new { source = "Anna@Contoso.test", target = targetEmail } },
            }));
            var batchId = created.GetProperty("batch").GetProperty("id").GetGuid();
            var done = await WaitBatch(admin, batchId);
            done.GetProperty("batch").GetProperty("status").GetString().Should().Be("DONE", done + string.Join(" | ", graph.Requests));
            var person = done.GetProperty("users")[0];
            person.GetProperty("sourceAddress").GetString().Should().Be("anna@contoso.test");
            (person.GetProperty("total").GetInt32(), person.GetProperty("imported").GetInt32(), person.GetProperty("failed").GetInt32())
                .Should().Be((6, 6, 0), "six messages outside the Outbox; the Q4 copy is merged, not stored twice");

            // Mail: one message per Message-ID, with the folders as labels and the read/flag state.
            var messages = await Db(db => (from m in db.Messages.IgnoreQueryFilters()
                                           where m.MailboxId == mailbox && m.ExpungedAt == null && m.DeletedAt == null
                                           select new { m.Id, m.Subject }).ToListAsync());
            messages.Select(m => m.Subject).Should().BeEquivalentTo(["Thư một " + t, "Thư hai " + t, "Thư đã gửi " + t, "Thư Q4 " + t, "Thư dự án cũ " + t]);
            var labels = await Db(db => db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == mailbox && l.SystemKey == null).Select(l => new { l.Id, l.Name, l.ParentId }).ToListAsync());
            var q4 = labels.Single(l => l.Name == "Q4");
            labels.Single(l => l.Id == q4.ParentId).Name.Should().Be("Dự án");
            labels.Should().NotContain(l => l.Name == "Hidden" || l.Name == "Archive");
            labels.Single(l => l.Name == "Dự án cũ").ParentId.Should().Be(labels.Single(l => l.Name == "Deleted Items").Id, "a deleted folder does not look like a live one");
            var first = messages.Single(m => m.Subject == "Thư một " + t).Id;
            var state = await Db(db => db.MessageLabels.IgnoreQueryFilters().Where(x => x.MessageId == first).Select(x => x.LabelId).ToListAsync());
            state.Should().Contain(q4.Id, "the copy filed in Q4 gave the message that label");
            var category = labels.Single(l => l.Name == "Khách hàng " + t);
            (category.ParentId, state.Contains(category.Id)).Should().Be((null, true), "an Outlook category is a label of that name");

            // Calendar: the series keeps its rule; the changed occurrence is its own event; changed and removed dates are excluded.
            var events = await Db(db => db.CalendarItems.IgnoreQueryFilters().Where(e => e.UserId == target).ToListAsync());
            events.Should().HaveCount(4);
            var meeting = events.Single(e => e.Uid == "uid-e1-" + t);
            (meeting.Summary, meeting.Location, meeting.StartAt, meeting.ShowAs, meeting.Private, meeting.MyResponse, meeting.IsOrganizer, meeting.ReminderMinutes, meeting.TimeZone)
                .Should().Be(("Họp dự án", "Phòng 2", new DateTimeOffset(2026, 12, 10, 2, 0, 0, TimeSpan.Zero), "TENTATIVE", true, "TENTATIVE", false, 15, "Asia/Bangkok"));
            meeting.Attendees.Should().Contain("binh@contoso.test").And.Contain("ACCEPTED");
            var series = events.Single(e => e.Uid == "uid-e2-" + t);
            series.RecurrenceRule.Should().Be("FREQ=WEEKLY;BYDAY=MO;COUNT=4");
            series.ExceptionDates.Should().BeEquivalentTo([new DateTimeOffset(2026, 12, 14, 2, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 21, 2, 0, 0, TimeSpan.Zero)]);
            var moved = events.Single(e => e.Uid == Invites.SplitUid("uid-e2-" + t, new DateTimeOffset(2026, 12, 14, 2, 0, 0, TimeSpan.Zero)));
            (moved.Summary, moved.StartAt, moved.RecurrenceRule).Should().Be(("Giao ban (dời giờ)", new DateTimeOffset(2026, 12, 14, 3, 0, 0, TimeSpan.Zero), (string?)null));
            (series.Color, meeting.Color).Should().Be(("green", (string?)null), "the first category with a colour gives the event its colour");
            var leave = events.Single(e => e.Uid == "uid-e3-" + t);
            (leave.AllDay, leave.StartAt, leave.EndAt, leave.ShowAs).Should().Be((true, new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero), "OOF"));

            // Contacts, with the contact folder as a group.
            var contacts = await Db(db => db.Contacts.IgnoreQueryFilters().Where(c => c.UserId == target).ToListAsync());
            contacts.Select(c => c.DisplayName).Should().BeEquivalentTo(["Nguyễn Văn Khách", "Trần Đối Tác", "Võ Thư Mục Con"]);
            var khach = contacts.Single(c => c.DisplayName == "Nguyễn Văn Khách");
            (khach.Org, khach.Title, khach.Birthday).Should().Be(("Contoso", "Giám đốc", "1980-05-17"));
            khach.Phones.Should().Contain("+84 90 000 0001");
            var group = await Db(db => db.ContactGroups.IgnoreQueryFilters().SingleAsync(g => g.UserId == target && g.Name == "Đối tác " + t));
            (await Db(db => db.ContactGroupMembers.IgnoreQueryFilters().CountAsync(m => m.GroupId == group.Id))).Should().Be(2, "the folder's contact, and Khách by its Outlook category");
            var vip = await Db(db => db.ContactGroups.IgnoreQueryFilters().SingleAsync(g => g.UserId == target && g.Name == "VIP " + t));
            (await Db(db => db.ContactGroupMembers.IgnoreQueryFilters().SingleAsync(m => m.GroupId == vip.Id))).ContactId.Should().Be(khach.Id);

            // Rules: the one BlueMail can say is a filter; the other is reported with its reason. Signatures: Graph has no API.
            var filters = await Db(db => db.Filters.IgnoreQueryFilters().Where(f => f.UserId == target && f.DeletedAt == null).ToListAsync());
            filters.Should().ContainSingle().Which.Criteria.Should().Be("from:pm@contoso.test");
            var actions = Application.Features.Rules.FilterActions.Parse(filters[0].Actions);
            (actions.LabelIds.Single(), actions.SkipInbox, actions.StopProcessing).Should().Be((q4.Id, true, true));
            var report = person.GetProperty("report");
            report.GetProperty("unmapped").EnumerateArray().Select(x => (x.GetProperty("workload").GetString(), x.GetProperty("item").GetString(), x.GetProperty("reason").GetString()))
                .Should().Equal(("CALENDAR", "Lịch dự án", "calendar_not_moved"), ("RULES", "Lời mời họp", "condition_isMeetingRequest"));
            var w = report.GetProperty("workloads");
            (w.GetProperty("CALENDAR").GetProperty("imported").GetInt32(), w.GetProperty("CONTACTS").GetProperty("imported").GetInt32(),
                w.GetProperty("RULES").GetProperty("imported").GetInt32(), w.GetProperty("SIGNATURES").GetProperty("error").GetString())
                .Should().Be((4, 3, 1, "signatures_not_available"));
            graph.Requests.Should().Contain(r => r.Contains("fi/messages?", StringComparison.Ordinal) && r.EndsWith("&page=2", StringComparison.Ordinal), "the next page was followed");
            graph.Requests.Count(r => r.StartsWith("/v1.0/users/anna@contoso.test/mailFolders/fs/messages", StringComparison.Ordinal)).Should().Be(2, "throttled once, asked again");
            graph.Requests.Should().NotContain(r => r.Contains("/messages/m6/", StringComparison.Ordinal), "the Outbox is not carried over");

            // A second run: only the new message and the changed meeting come over; nothing is doubled.
            graph.Mail["m7"] = Mime("m7-" + t, "Thư mới " + t);
            graph.Inbox2.Add(new { id = "m7", isRead = false, flag = new { flagStatus = "notFlagged" }, receivedDateTime = "2026-11-20T02:00:00Z" });
            // One the source cannot hand over, with an id longer than an error row keeps (BUG-232): reported, the rest still comes.
            var unreadable = new { id = "u" + new string('x', 2999), isRead = false, flag = new { flagStatus = "notFlagged" }, receivedDateTime = "2026-11-20T02:00:00Z" };
            graph.Inbox2.Add(unreadable);
            graph.EventChangeKey = "ck2";
            graph.EventSubject = "Họp dự án (đổi phòng)";
            var run = await Data(await admin.PostAsync($"/api/v1/admin/migration/batches/{batchId}/run", null));
            run.GetProperty("started").GetInt32().Should().Be(1);
            var again = (await WaitBatch(admin, batchId)).GetProperty("users")[0];
            (again.GetProperty("imported").GetInt32(), again.GetProperty("skipped").GetInt32(), again.GetProperty("failed").GetInt32()).Should().Be((1, 6, 1), again.ToString());
            (await Db(db => db.ImportErrors.IgnoreQueryFilters().Where(e => e.Code == "source_unreadable" && e.Detail!.StartsWith("uxxx")).Select(e => e.Detail!.Length).ToListAsync()))
                .Should().Equal([2000], "the source's id is kept cut to the column");
            graph.Inbox2.Remove(unreadable);
            var w2 = again.GetProperty("report").GetProperty("workloads");
            (w2.GetProperty("CALENDAR").GetProperty("updated").GetInt32(), w2.GetProperty("CALENDAR").GetProperty("skipped").GetInt32(),
                w2.GetProperty("CONTACTS").GetProperty("skipped").GetInt32(), w2.GetProperty("RULES").GetProperty("skipped").GetInt32()).Should().Be((1, 3, 3, 1));
            (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == mailbox && m.ExpungedAt == null))).Should().Be(6);
            (await Db(db => db.CalendarItems.IgnoreQueryFilters().CountAsync(e => e.UserId == target))).Should().Be(4);
            (await Db(db => db.CalendarItems.IgnoreQueryFilters().SingleAsync(e => e.Uid == "uid-e1-" + t))).Summary.Should().Be("Họp dự án (đổi phòng)");
            (await Db(db => db.Contacts.IgnoreQueryFilters().CountAsync(c => c.UserId == target))).Should().Be(3);
            graph.Requests.Count(r => r.Contains("/messages/m1/", StringComparison.Ordinal)).Should().Be(1, "what was moved is not downloaded again");

            // A contact the person deleted in BlueMail stays deleted, even when it changed at the source.
            await Db(async db =>
            {
                var c = await db.Contacts.IgnoreQueryFilters().SingleAsync(x => x.UserId == target && x.DisplayName == "Nguyễn Văn Khách");
                c.DeletedAt = DateTimeOffset.UtcNow;
                return await db.SaveChangesAsync();
            });
            graph.ContactChangeKey = "c1v2";
            await Data(await admin.PostAsync($"/api/v1/admin/migration/batches/{batchId}/run", null));
            var third = (await WaitBatch(admin, batchId)).GetProperty("users")[0].GetProperty("report").GetProperty("workloads").GetProperty("CONTACTS");
            (third.GetProperty("imported").GetInt32(), third.GetProperty("updated").GetInt32(), third.GetProperty("skipped").GetInt32()).Should().Be((0, 0, 3));
            (await Db(db => db.Contacts.IgnoreQueryFilters().CountAsync(c => c.UserId == target && c.DeletedAt == null))).Should().Be(2);

            // Someone not in the source directory: that person fails with the reason; nobody else is touched.
            var (_, other, _) = await NewTarget("ghost");
            var otherEmail = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == other).Select(u => u.PrimaryEmail).SingleAsync());
            var ghost = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = connId, name = "Đợt 2 " + t, workloads = new[] { "MAIL" }, users = new[] { new { source = "ghost@contoso.test", target = otherEmail } },
            }));
            var failed = await WaitBatch(admin, ghost.GetProperty("batch").GetProperty("id").GetGuid());
            failed.GetProperty("batch").GetProperty("status").GetString().Should().Be("FAILED");
            failed.GetProperty("users")[0].GetProperty("error").GetString().Should().Be("migration_source_user_not_found");

            // Only recent mail: a batch limited to mail received since 15 November asks Graph for that and moves only m7.
            (await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = connId, name = "Đợt 3 " + t, workloads = new[] { "MAIL" }, mailSince = DateTimeOffset.UtcNow.AddDays(2),
                users = new[] { new { source = "anna@contoso.test", target = otherEmail } },
            })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "a limit in the future would move nothing");
            var recent = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = connId, name = "Đợt 3 " + t, workloads = new[] { "MAIL" }, mailSince = "2026-11-15T07:00:00+07:00",
                users = new[] { new { source = "anna@contoso.test", target = otherEmail } },
            }));
            recent.GetProperty("batch").GetProperty("mailSince").GetDateTimeOffset().Should().Be(new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.Zero));
            var recentDone = await WaitBatch(admin, recent.GetProperty("batch").GetProperty("id").GetGuid());
            var recentPerson = recentDone.GetProperty("users")[0];
            (recentPerson.GetProperty("total").GetInt32(), recentPerson.GetProperty("imported").GetInt32()).Should().Be((1, 1), recentDone.ToString());
            graph.Requests.Where(r => r.Contains("/mailFolders/fi/messages", StringComparison.Ordinal) && r.Contains("filter", StringComparison.Ordinal))
                .Select(Uri.UnescapeDataString).Should().NotBeEmpty().And.OnlyContain(r => r.Contains("$filter=receivedDateTime ge 2026-11-15T00:00:00Z", StringComparison.Ordinal));

            // A wrong secret: checked, not stored as working; the batch cannot run without one.
            await Data(await admin.PutAsJsonAsync($"/api/v1/admin/migration/connections/{connId}", new { secret = "wrong" }));
            var bad = await Data(await admin.PostAsJsonAsync($"/api/v1/admin/migration/connections/{connId}/check", new { }));
            (bad.GetProperty("check").GetProperty("signedIn").GetBoolean(), bad.GetProperty("check").GetProperty("signInError").GetString())
                .Should().Be((false, "migration_app_refused"));
            await Data(await admin.DeleteAsync($"/api/v1/admin/migration/connections/{connId}/secret"));
            var noSecret = await admin.PostAsync($"/api/v1/admin/migration/batches/{batchId}/run", null);
            noSecret.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await noSecret.Content.ReadAsStringAsync()).Should().Contain("migration_secret_missing");
            (await admin.DeleteAsync($"/api/v1/admin/migration/connections/{connId}")).StatusCode.Should().Be(HttpStatusCode.Conflict, "its batches' reports still name it");

            // Audit rows name the changes, never the secret.
            var audit = await Db(db => db.AuditLogs.IgnoreQueryFilters().Where(a => a.EntityId == connId.ToString() || a.EntityId == batchId.ToString())
                .Select(a => new { a.Action, a.NewValue }).ToListAsync());
            audit.Select(a => a.Action).Should().Contain(["migration.connection.create", "migration.connection.update", "migration.connection.secret_delete",
                "migration.batch.create", "migration.batch.run"]);
            audit.Should().NotContain(a => a.NewValue != null && (a.NewValue.Contains(FakeGraph.Secret) || a.NewValue.Contains("wrong")));
            (await Db(db => db.MigrationConnections.IgnoreQueryFilters().Where(c => c.Id == connId).Select(c => c.SecretCipher).SingleAsync())).Should().BeNull();
        }
        finally
        {
            http.Handler = null;
            http.MaxRetryDelay = TimeSpan.FromSeconds(60);
        }
    }

    /// <summary>
    /// Google's token endpoint (JWT bearer grant: the assertion's signature is checked with the service account's public key and
    /// the person in "sub" must be in the Workspace), Gmail (labels, raw messages, filters, send-as signatures), Calendar
    /// (a daily series with one cancelled and one changed occurrence) and People.
    /// </summary>
    private sealed class FakeGoogle(RSA key, string tag) : HttpMessageHandler
    {
        public const string ServiceAccount = "mover@bluemail-move.iam.gserviceaccount.com";
        public List<string> Requests { get; } = [];

        /// <summary>Answers to come that say "slow down" the way Google does: 403 with a reason.</summary>
        public int Busy { get; set; }

        /// <summary>After the first run: one more occurrence cancelled (the series itself keeps its etag), and the series listed twice.</summary>
        public bool Later { get; set; }

        private static HttpResponseMessage Json(object o, HttpStatusCode s = HttpStatusCode.OK) => new(s) { Content = JsonContent.Create(o) };

        private static string B64Url(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (request.Method == HttpMethod.Post && uri.Host == "oauth2.googleapis.com")
            {
                var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                var parts = (form["assertion"] ?? "").Split('.');
                static byte[] Raw(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '='));
                if (form["grant_type"] != "urn:ietf:params:oauth:grant-type:jwt-bearer" || parts.Length != 3
                    || !key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Raw(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                {
                    return Json(new { error = "invalid_grant", error_description = "Invalid JWT Signature." }, HttpStatusCode.BadRequest);
                }

                using var claims = JsonDocument.Parse(Raw(parts[1]));
                var sub = claims.RootElement.TryGetProperty("sub", out var s) ? s.GetString() : null;
                if (claims.RootElement.GetProperty("iss").GetString() != ServiceAccount || (sub is not null && sub != "binh@workspace.test"))
                {
                    return Json(new { error = "invalid_grant", error_description = "Invalid email or User ID" }, HttpStatusCode.BadRequest);
                }

                return Json(new { access_token = "g:" + (sub ?? "sa"), expires_in = 3599, token_type = "Bearer" });
            }

            request.Method.Should().Be(HttpMethod.Get, "a migration never writes to the source");
            Requests.Add(uri.Host + path + uri.Query);
            if (request.Headers.Authorization?.Parameter != "g:binh@workspace.test")
            {
                return Json(new { error = new { code = 401 } }, HttpStatusCode.Unauthorized);
            }

            if (Busy > 0 && path == "/gmail/v1/users/me/messages/g1")
            {
                Busy--;
                return Json(new { error = new { code = 403, message = "User Rate Limit Exceeded", errors = new[] { new { domain = "usageLimits", reason = "userRateLimitExceeded" } } } },
                    HttpStatusCode.Forbidden);
            }

            string Raw822(string id, string subject) => B64Url($"From: a@khach.test\r\nTo: binh@workspace.test\r\nSubject: {subject}\r\nMessage-ID: <{id}-{tag}@gmail.test>\r\n\r\nbody\r\n");
            return (uri.Host, path) switch
            {
                ("www.googleapis.com", "/calendar/v3/calendars/primary") => Json(new { id = "binh@workspace.test", timeZone = "Asia/Ho_Chi_Minh" }),
                ("gmail.googleapis.com", "/gmail/v1/users/me/profile") => Json(new { emailAddress = "binh@workspace.test", messagesTotal = 2 }),
                ("gmail.googleapis.com", "/gmail/v1/users/me/labels") => Json(new
                {
                    labels = new object[] { new { id = "INBOX", name = "INBOX", type = "system" }, new { id = "Label_1", name = "Khách/VIP", type = "user" } },
                }),
                ("gmail.googleapis.com", "/gmail/v1/users/me/messages") when !uri.Query.Contains("pageToken", StringComparison.Ordinal) =>
                    Json(new { messages = new[] { new { id = "g1", threadId = "t1" } }, nextPageToken = "p2" }),
                ("gmail.googleapis.com", "/gmail/v1/users/me/messages") => Json(new { messages = new[] { new { id = "g2", threadId = "t2" } } }),
                ("gmail.googleapis.com", "/gmail/v1/users/me/messages/g1") => Json(new
                {
                    id = "g1", labelIds = new[] { "INBOX", "UNREAD", "Label_1", "CATEGORY_UPDATES" }, internalDate = "1796608800000", sizeEstimate = 200,
                    raw = Raw822("g1", "Gmail một " + tag),
                }),
                ("gmail.googleapis.com", "/gmail/v1/users/me/messages/g2") => Json(new
                {
                    id = "g2", labelIds = new[] { "SENT", "STARRED" }, internalDate = "1796612400000", sizeEstimate = 200, raw = Raw822("g2", "Gmail hai " + tag),
                }),
                ("gmail.googleapis.com", "/gmail/v1/users/me/settings/filters") => Json(new
                {
                    filter = new[] { new { id = "fl1", criteria = new { from = "vip@khach.test" }, action = new { addLabelIds = new[] { "Label_1", "IMPORTANT" }, removeLabelIds = new[] { "INBOX" } } } },
                }),
                ("gmail.googleapis.com", "/gmail/v1/users/me/settings/sendAs") => Json(new
                {
                    sendAs = new[] { new { sendAsEmail = "binh@workspace.test", displayName = "Bình", isPrimary = true, isDefault = true, signature = "<b>Bình</b> - Phòng KD<script>alert(1)</script>" } },
                }),
                ("www.googleapis.com", "/calendar/v3/calendars/primary/events") when Later && !uri.Query.Contains("pageToken", StringComparison.Ordinal) => Json(new
                {
                    items = new object[]
                    {
                        new { id = "x1_20261208T020000Z", status = "cancelled", recurringEventId = "x1", originalStartTime = new { dateTime = "2026-12-08T09:00:00+07:00", timeZone = "Asia/Ho_Chi_Minh" } },
                        new
                        {
                            id = "x1", iCalUID = "x1-" + tag + "@google.com", etag = "\"1\"", status = "confirmed", summary = "Đứng máy", start = new { dateTime = "2026-12-08T09:00:00+07:00", timeZone = "Asia/Ho_Chi_Minh" },
                            end = new { dateTime = "2026-12-08T09:15:00+07:00", timeZone = "Asia/Ho_Chi_Minh" }, recurrence = new[] { "RRULE:FREQ=DAILY;COUNT=3" },
                        },
                    },
                    nextPageToken = "e2",
                }),
                ("www.googleapis.com", "/calendar/v3/users/me/calendarList") => Json(new
                {
                    items = new object[]
                    {
                        new { id = "binh@workspace.test", summary = "Bình", primary = true, accessRole = "owner", defaultReminders = new[] { new { method = "email", minutes = 60 }, new { method = "popup", minutes = 30 } } },
                        new { id = "c2@group.calendar.google.com", summary = "Lịch ca trực", accessRole = "owner" },
                    },
                }),
                ("www.googleapis.com", "/calendar/v3/calendars/primary/events") => Json(new
                {
                    items = new object[]
                    {
                        // Invited to one occurrence of somebody's series: the series itself is not in the calendar.
                        new
                        {
                            id = "y1_20261215T070000Z", iCalUID = "y1-" + tag + "@google.com", status = "confirmed", recurringEventId = "y1", summary = "Khách mời một buổi",
                            originalStartTime = new { dateTime = "2026-12-15T14:00:00+07:00", timeZone = "Asia/Ho_Chi_Minh" },
                            start = new { dateTime = "2026-12-15T14:00:00+07:00", timeZone = "Asia/Ho_Chi_Minh" }, end = new { dateTime = "2026-12-15T15:00:00+07:00", timeZone = "Asia/Ho_Chi_Minh" },
                            organizer = new { email = "boss@workspace.test" }, reminders = new { useDefault = true },
                        },
                        new { id = "x1_20261209T020000Z", status = "cancelled", recurringEventId = "x1", originalStartTime = new { dateTime = "2026-12-09T09:00:00+07:00", timeZone = "Asia/Ho_Chi_Minh" } },
                        new
                        {
                            id = "x1", iCalUID = "x1-" + tag + "@google.com", etag = "\"1\"", status = "confirmed", summary = "Đứng máy", colorId = "7", start = new { dateTime = "2026-12-08T09:00:00+07:00", timeZone = "Asia/Ho_Chi_Minh" },
                            end = new { dateTime = "2026-12-08T09:15:00+07:00", timeZone = "Asia/Ho_Chi_Minh" }, recurrence = new[] { "RRULE:FREQ=DAILY;COUNT=3", "RDATE;TZID=Asia/Ho_Chi_Minh:20261219T090000" },
                            hangoutLink = "https://meet.google.com/abc-defg-hij", description = "Mang số liệu",
                            organizer = new { email = "binh@workspace.test", self = true }, reminders = new { useDefault = false, overrides = new[] { new { method = "popup", minutes = 10 } } },
                        },
                        new
                        {
                            id = "x1_20261210T020000Z", iCalUID = "x1-" + tag + "@google.com", status = "confirmed", recurringEventId = "x1", summary = "Đứng máy (muộn)",
                            originalStartTime = new { dateTime = "2026-12-10T09:00:00+07:00", timeZone = "Asia/Ho_Chi_Minh" },
                            start = new { dateTime = "2026-12-10T10:00:00+07:00", timeZone = "Asia/Ho_Chi_Minh" }, end = new { dateTime = "2026-12-10T10:15:00+07:00", timeZone = "Asia/Ho_Chi_Minh" },
                        },
                    },
                }),
                ("people.googleapis.com", "/v1/people/me/connections") => Json(new
                {
                    connections = new[]
                    {
                        new
                        {
                            resourceName = "people/c1", etag = "%E1", names = new[] { new { displayName = "Lê Khách" } },
                            emailAddresses = new[] { new { value = $"le-{tag}@khach.test", type = "work" } }, phoneNumbers = new[] { new { value = "0900000003", type = "mobile" } },
                            birthdays = new[] { new { date = new { month = 3, day = 8 } } },
                            memberships = new[] { "contactGroups/myContacts", "contactGroups/starred", "contactGroups/family", "contactGroups/9a1" }
                                .Select(g => new { contactGroupMembership = new { contactGroupResourceName = g } }).ToArray(),
                        },
                    },
                }),
                ("people.googleapis.com", "/v1/contactGroups") => Json(new
                {
                    contactGroups = new object[]
                    {
                        new { resourceName = "contactGroups/myContacts", groupType = "SYSTEM_CONTACT_GROUP", name = "myContacts", formattedName = "My Contacts" },
                        new { resourceName = "contactGroups/starred", groupType = "SYSTEM_CONTACT_GROUP", name = "starred", formattedName = "Starred" },
                        new { resourceName = "contactGroups/family", groupType = "SYSTEM_CONTACT_GROUP", name = "family", formattedName = "Family" },
                        new { resourceName = "contactGroups/9a1", groupType = "USER_CONTACT_GROUP", name = "Khách hàng " + tag, formattedName = "Khách hàng " + tag },
                    },
                }),
                _ => Json(new { error = new { code = 404, message = path } }, HttpStatusCode.NotFound),
            };
        }
    }

    [Fact]
    public async Task A_google_workspace_person_moves_with_labels_filters_signature_calendar_and_contacts()
    {
        using var rsa = RSA.Create(2048);
        var t = Guid.NewGuid().ToString("N")[..8];
        var google = new FakeGoogle(rsa, t);
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        http.Handler = google;
        try
        {
            using var admin = await Admin();
            var (_, target, mailbox) = await NewTarget("binh");
            var targetEmail = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.PrimaryEmail).SingleAsync());
            var keyFile = JsonSerializer.Serialize(new
            {
                type = "service_account", project_id = "bluemail-move", private_key_id = "k1", private_key = rsa.ExportPkcs8PrivateKeyPem(),
                client_email = FakeGoogle.ServiceAccount, client_id = "1234567890",
            });
            (await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new { kind = "GOOGLE", name = "bad " + t, serviceAccountKey = "{\"type\":\"user\"}" }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new { kind = "GOOGLE", name = "Workspace " + t, serviceAccountKey = keyFile }));
            conn.GetProperty("clientEmail").GetString().Should().Be(FakeGoogle.ServiceAccount);
            conn.ToString().Should().NotContain("PRIVATE KEY");
            var connId = conn.GetProperty("id").GetGuid();

            var check = (await Data(await admin.PostAsJsonAsync($"/api/v1/admin/migration/connections/{connId}/check", new { testAddress = "binh@workspace.test" }))).GetProperty("check");
            (check.GetProperty("canReadMail").GetBoolean(), check.GetProperty("canReadCalendar").GetBoolean(), check.GetProperty("canReadContacts").GetBoolean())
                .Should().Be((true, true, true));
            var outsider = (await Data(await admin.PostAsJsonAsync($"/api/v1/admin/migration/connections/{connId}/check", new { testAddress = "ghost@workspace.test" })))
                .GetProperty("check");
            outsider.GetProperty("detail").GetString().Should().Be("migration_delegation_refused");

            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = connId, name = "Google " + t, workloads = new[] { "MAIL", "CALENDAR", "CONTACTS", "RULES", "SIGNATURES" },
                users = new[] { new { source = "binh@workspace.test", target = targetEmail } },
            }));
            var done = await WaitBatch(admin, created.GetProperty("batch").GetProperty("id").GetGuid());
            done.GetProperty("batch").GetProperty("status").GetString().Should().Be("DONE", done.ToString());

            var subjects = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == mailbox && m.ExpungedAt == null).Select(m => m.Subject).ToListAsync());
            subjects.Should().BeEquivalentTo(["Gmail một " + t, "Gmail hai " + t]);
            var labels = await Db(db => db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == mailbox && l.SystemKey == null).Select(l => l.Name).ToListAsync());
            labels.Should().Contain(["Khách", "VIP"]);

            var filter = await Db(db => db.Filters.IgnoreQueryFilters().SingleAsync(f => f.UserId == target && f.DeletedAt == null));
            filter.Criteria.Should().Be("from:(vip@khach.test)");
            var actions = Application.Features.Rules.FilterActions.Parse(filter.Actions);
            (actions.SkipInbox, actions.Important, actions.LabelIds.Count).Should().Be((true, "ALWAYS", 1));

            var signature = await Db(db => db.Signatures.IgnoreQueryFilters().SingleAsync(s => s.UserId == target));
            signature.Html.Should().Contain("<b>Bình</b>").And.NotContain("script");
            (signature.IsDefaultNew, signature.FromAddress).Should().Be((true, (string?)null));

            var events = await Db(db => db.CalendarItems.IgnoreQueryFilters().Where(e => e.UserId == target).ToListAsync());
            var series = events.Single(e => e.RecurrenceRule != null);
            (series.Uid, series.RecurrenceRule, series.TimeZone, series.ReminderMinutes, series.IsOrganizer)
                .Should().Be(("x1-" + t + "@google.com", "FREQ=DAILY;COUNT=3", "Asia/Ho_Chi_Minh", 10, true));
            series.ExceptionDates.Should().BeEquivalentTo([new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 10, 2, 0, 0, TimeSpan.Zero)]);
            events.Where(e => e.RecurrenceRule == null).Select(e => e.Summary).Should().BeEquivalentTo(["Đứng máy (muộn)", "Khách mời một buổi", "Đứng máy"]);
            series.Description.Should().Be("https://meet.google.com/abc-defg-hij\n\nMang số liệu", "the way into the online meeting (BUG-712)");
            events.Single(e => e.RecurrenceRule == null && e.Summary == "Đứng máy").StartAt.Should().Be(new DateTimeOffset(2026, 12, 19, 2, 0, 0, TimeSpan.Zero), "a date added to the series (BUG-712)");
            var alone = events.Single(e => e.Summary == "Khách mời một buổi"); // BUG-698
            alone.Uid.Should().Be(Application.Features.Calendar.Invites.SplitUid("y1-" + t + "@google.com", new DateTimeOffset(2026, 12, 15, 7, 0, 0, TimeSpan.Zero)), "a change or cancellation of it finds it");
            alone.ReminderMinutes.Should().Be(30, "it keeps the calendar's own reminders (BUG-699)");
            done.GetProperty("users")[0].GetProperty("report").GetProperty("unmapped").EnumerateArray()
                .Select(x => (x.GetProperty("workload").GetString(), x.GetProperty("item").GetString(), x.GetProperty("reason").GetString()))
                .Should().Equal(("CALENDAR", "Lịch ca trực", "calendar_not_moved"));
            series.Color.Should().Be("teal", "Google's Peacock colour");

            var contact = await Db(db => db.Contacts.IgnoreQueryFilters().SingleAsync(c => c.UserId == target));
            (contact.DisplayName, contact.Birthday).Should().Be(("Lê Khách", "--03-08"));
            contact.IsFavorite.Should().BeTrue("the contact is starred in Google");
            (await Db(db => db.ContactGroupMembers.IgnoreQueryFilters().Where(m => m.ContactId == contact.Id)
                    .Join(db.ContactGroups.IgnoreQueryFilters(), m => m.GroupId, g => g.Id, (m, g) => g.Name).ToListAsync()))
                .Should().BeEquivalentTo(["Family", "Khách hàng " + t]);
            google.Requests.Should().Contain(r => r.Contains("pageToken=p2", StringComparison.Ordinal));

            // BUG-577: run again after one more occurrence was cancelled at Google. The series keeps its own etag, so it counted as
            // unchanged and the person had a meeting that is off; a series listed twice (the list moved between two pages) ended the calendar.
            google.Later = true;
            var batchId = created.GetProperty("batch").GetProperty("id").GetGuid();
            await Data(await admin.PostAsync($"/api/v1/admin/migration/batches/{batchId}/run", null));
            var again = await WaitBatch(admin, batchId);
            again.GetProperty("batch").GetProperty("status").GetString().Should().Be("DONE", again.ToString());
            (await Db(db => db.CalendarItems.IgnoreQueryFilters().SingleAsync(e => e.Id == series.Id))).ExceptionDates.Should().HaveCount(3, again.ToString());
            (await Db(db => db.CalendarItems.IgnoreQueryFilters().CountAsync(e => e.UserId == target))).Should().Be(4);
        }
        finally
        {
            http.Handler = null;
        }
    }

    [Fact]
    public async Task What_no_longer_fits_is_reported_not_counted_as_moved_before()
    {
        // BUG-701: with the most filters and signatures already there, the report said "skipped", as for what an earlier run had moved.
        using var rsa = RSA.Create(2048);
        var t = Guid.NewGuid().ToString("N")[..8];
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        http.Handler = new FakeGoogle(rsa, t);
        try
        {
            using var admin = await Admin();
            var (tenant, target, mailbox) = await NewTarget("full");
            var targetEmail = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.PrimaryEmail).SingleAsync());
            await Db(async db =>
            {
                db.Filters.AddRange(Enumerable.Range(1, Application.Features.Rules.FilterRules.MaxFilters).Select(i => new Domain.Mail.MailFilter
                {
                    Id = Guid.NewGuid(), TenantId = tenant, UserId = target, MailboxId = mailbox, SortOrder = i, Criteria = "from:a" + i + "@x.test", Actions = "{}", CreatedAt = DateTimeOffset.UtcNow,
                }));
                db.Signatures.AddRange(Enumerable.Range(1, Application.Features.Sending.SaveSignatureHandler.MaxSignatures).Select(i => new Domain.Mail.Signature
                {
                    Id = Guid.NewGuid(), TenantId = tenant, UserId = target, Name = "s" + i, Html = "x", CreatedAt = DateTimeOffset.UtcNow,
                }));
                return await db.SaveChangesAsync();
            });
            var keyFile = JsonSerializer.Serialize(new
            {
                type = "service_account", private_key_id = "k1", private_key = rsa.ExportPkcs8PrivateKeyPem(), client_email = FakeGoogle.ServiceAccount, client_id = "1234567890",
            });
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new { kind = "GOOGLE", name = "Full " + t, serviceAccountKey = keyFile }));
            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = conn.GetProperty("id").GetGuid(), name = "Full " + t, workloads = new[] { "RULES", "SIGNATURES" },
                users = new[] { new { source = "binh@workspace.test", target = targetEmail } },
            }));
            var report = (await WaitBatch(admin, created.GetProperty("batch").GetProperty("id").GetGuid())).GetProperty("users")[0].GetProperty("report");
            report.GetProperty("unmapped").EnumerateArray().Select(x => (x.GetProperty("workload").GetString(), x.GetProperty("reason").GetString()))
                .Should().BeEquivalentTo([("RULES", "limit_reached"), ("SIGNATURES", "limit_reached")]);
            foreach (var w in new[] { "RULES", "SIGNATURES" })
            {
                var c = report.GetProperty("workloads").GetProperty(w);
                (c.GetProperty("skipped").GetInt32(), c.GetProperty("failed").GetInt32()).Should().Be((0, 1), w);
            }
        }
        finally
        {
            http.Handler = null;
        }
    }

    [Fact]
    public async Task A_message_the_source_fails_at_is_reported_and_the_others_are_moved()
    {
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var graph = new FakeGraph();
        foreach (var id in new[] { "m1", "m2", "m3", "m4", "m5" })
        {
            graph.Mail[id] = Mime(id + "-" + graph.Tag, id + " " + graph.Tag);
        }

        graph.Broken.Add("m2");
        http.Handler = graph;
        http.MaxRetryDelay = TimeSpan.FromMilliseconds(1);
        try
        {
            using var admin = await Admin();
            var (_, target, mailbox) = await NewTarget("broken");
            var email = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.PrimaryEmail).SingleAsync());
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
            {
                kind = "M365", name = "Broken " + graph.Tag, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = FakeGraph.Secret,
            }));
            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = conn.GetProperty("id").GetGuid(), name = "Broken " + graph.Tag, workloads = new[] { "MAIL" },
                users = new[] { new { source = "anna@contoso.test", target = email } },
            }));
            var batch = created.GetProperty("batch").GetProperty("id").GetGuid();
            var person = (await WaitBatch(admin, batch)).GetProperty("users")[0];
            (person.GetProperty("status").GetString(), person.GetProperty("imported").GetInt32(), person.GetProperty("failed").GetInt32()).Should().Be(("DONE", 4, 1), person.ToString());
            var job = person.GetProperty("jobId").GetGuid();
            (await Db(db => db.ImportErrors.IgnoreQueryFilters().Where(e => e.JobId == job).Select(e => e.Code).ToListAsync())).Should().Equal("source_unreadable");

            // It comes with the next run once the source can give it.
            graph.Broken.Clear();
            await Data(await admin.PostAsync($"/api/v1/admin/migration/batches/{batch}/run", null));
            (await WaitBatch(admin, batch)).GetProperty("users")[0].GetProperty("imported").GetInt32().Should().Be(1);
            (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == mailbox))).Should().Be(5);

            // A source that fails at everything is away: the job says so instead of listing a whole mailbox as unreadable.
            var (_, second, _) = await NewTarget("away");
            var secondEmail = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == second).Select(u => u.PrimaryEmail).SingleAsync());
            graph.Broken.UnionWith(graph.Mail.Keys);
            created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = conn.GetProperty("id").GetGuid(), name = "Away " + graph.Tag, workloads = new[] { "MAIL" },
                users = new[] { new { source = "anna@contoso.test", target = secondEmail } },
            }));
            person = (await WaitBatch(admin, created.GetProperty("batch").GetProperty("id").GetGuid())).GetProperty("users")[0];
            (person.GetProperty("status").GetString(), person.GetProperty("error").GetString()).Should().Be(("FAILED", "import_connection_failed"), person.ToString());
        }
        finally
        {
            http.Handler = null;
            http.MaxRetryDelay = TimeSpan.FromSeconds(60);
        }
    }

    [Fact]
    public async Task Googles_rate_limit_is_waited_out_and_not_taken_for_a_missing_permission()
    {
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var t = Guid.NewGuid().ToString("N")[..8];
        using var rsa = RSA.Create(2048);
        var google = new FakeGoogle(rsa, t) { Busy = 2 };
        http.Handler = google;
        http.MaxRetryDelay = TimeSpan.FromMilliseconds(1);
        try
        {
            using var admin = await Admin();
            var (_, target, _) = await NewTarget("busy");
            var email = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.PrimaryEmail).SingleAsync());
            var keyFile = JsonSerializer.Serialize(new
            {
                type = "service_account", private_key_id = "k1", private_key = rsa.ExportPkcs8PrivateKeyPem(), client_email = FakeGoogle.ServiceAccount, client_id = "1234567890",
            });
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new { kind = "GOOGLE", name = "Busy " + t, serviceAccountKey = keyFile }));
            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = conn.GetProperty("id").GetGuid(), name = "Busy " + t, workloads = new[] { "MAIL" }, users = new[] { new { source = "binh@workspace.test", target = email } },
            }));
            var batch = created.GetProperty("batch").GetProperty("id").GetGuid();
            var person = (await WaitBatch(admin, batch)).GetProperty("users")[0];
            (person.GetProperty("status").GetString(), person.GetProperty("imported").GetInt32(), google.Busy).Should().Be(("DONE", 2, 0), person.ToString());
            person.GetProperty("report").GetProperty("workloads").GetProperty("MAIL").GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);
        }
        finally
        {
            http.Handler = null;
            http.MaxRetryDelay = TimeSpan.FromSeconds(60);
        }
    }

    [Fact]
    public async Task A_check_is_of_the_application_and_secret_it_was_made_with()
    {
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var graph = new FakeGraph();
        http.Handler = graph;
        try
        {
            using var admin = await Admin();
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
            {
                kind = "M365", name = "Check " + graph.Tag, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = FakeGraph.Secret,
            }));
            var url = $"/api/v1/admin/migration/connections/{conn.GetProperty("id").GetGuid()}";
            async Task<bool?> SignedIn(Task<HttpResponseMessage> answer) =>
                (await Data(await answer)).GetProperty("check") is { ValueKind: JsonValueKind.Object } check ? check.GetProperty("signedIn").GetBoolean() : null;

            (await SignedIn(admin.PostAsJsonAsync(url + "/check", new { }))).Should().BeTrue();
            (await SignedIn(admin.PutAsJsonAsync(url, new { name = "Check 2 " + graph.Tag, clientId = FakeGraph.App }))).Should().BeTrue("the application is the same");
            (await SignedIn(admin.PutAsJsonAsync(url, new { clientId = Guid.NewGuid() }))).Should().BeNull("nobody checked the new application");
            (await SignedIn(admin.PutAsJsonAsync(url, new { clientId = FakeGraph.App }))).Should().BeNull();

            // The secret is replaced while the old one is being checked.
            graph.OnToken = async () =>
            {
                graph.OnToken = null;
                (await admin.PutAsJsonAsync(url, new { secret = "another" })).EnsureSuccessStatusCode();
                return null;
            };
            (await SignedIn(admin.PostAsJsonAsync(url + "/check", new { }))).Should().BeNull("the result is the old secret's");
            (await SignedIn(admin.PostAsJsonAsync(url + "/check", new { }))).Should().BeFalse();
        }
        finally
        {
            http.Handler = null;
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 1, "migration_connection_failed")]
    [InlineData(HttpStatusCode.ServiceUnavailable, 1, "migration_connection_failed")]
    [InlineData(HttpStatusCode.Unauthorized, 1, "migration_app_refused")]
    [InlineData(HttpStatusCode.Unauthorized, 2, "migration_app_refused")]
    public async Task A_busy_token_endpoint_is_not_a_refused_application(HttpStatusCode status, int atToken, string code)
    {
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var graph = new FakeGraph();
        var asked = 0;
        graph.OnToken = () => Task.FromResult(++asked == atToken ? new HttpResponseMessage(status) { Content = JsonContent.Create(new { error = "x" }) } : null);
        http.Handler = graph;
        try
        {
            using var admin = await Admin();
            var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
            {
                kind = "M365", name = "Token " + graph.Tag, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = FakeGraph.Secret,
            }))).GetProperty("id").GetGuid();
            var check = (await Data(await admin.PostAsJsonAsync($"/api/v1/admin/migration/connections/{id}/check", new { }))).GetProperty("check");
            (check.GetProperty("signedIn").GetBoolean(), check.GetProperty("signInError").GetString()).Should().Be((false, code));
            if (atToken == 1)
            {
                var tokens = new Application.Features.Migration.M365AppTokens(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()) { BackchannelHandler = new Fixed(status) };
                var ask = () => tokens.TokenAsync("contoso.test", FakeGraph.App, "x", default);
                if (code == "migration_app_refused")
                {
                    (await ask()).Should().BeNull();
                }
                else
                {
                    await ask.Should().ThrowAsync<HttpRequestException>("the import over IMAP asks the same endpoint");
                }
            }
        }
        finally
        {
            http.Handler = null;
        }
    }

    private sealed class Fixed(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(status));
    }

    [Fact]
    public async Task An_item_with_a_very_long_source_id_is_known_again_at_the_next_run()
    {
        var http = stack.Api.Services.GetRequiredService<CloudHttp>();
        var graph = new FakeGraph();
        string Event(string subject, string version) => JsonSerializer.Serialize(new
        {
            id = new string('x', 1600), iCalUId = "uid-longid-" + graph.Tag, changeKey = version, type = "singleInstance", subject, isAllDay = false, isOrganizer = true, showAs = "busy",
            start = new { dateTime = "2026-12-10T02:00:00.0000000", timeZone = "UTC" }, end = new { dateTime = "2026-12-10T03:00:00.0000000", timeZone = "UTC" }, originalStartTimeZone = "UTC",
        });
        graph.RawEvents = Event("Before", "v1");
        http.Handler = graph;
        try
        {
            using var admin = await Admin();
            var (_, target, _) = await NewTarget("longid");
            var email = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == target).Select(u => u.PrimaryEmail).SingleAsync());
            var conn = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
            {
                kind = "M365", name = "Long " + graph.Tag, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = FakeGraph.Secret,
            }));
            var created = await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/batches", new
            {
                connectionId = conn.GetProperty("id").GetGuid(), name = "Long " + graph.Tag, workloads = new[] { "CALENDAR" }, users = new[] { new { source = "anna@contoso.test", target = email } },
            }));
            var batch = created.GetProperty("batch").GetProperty("id").GetGuid();
            async Task<(int, int, int)> Counts()
            {
                var c = (await WaitBatch(admin, batch)).GetProperty("users")[0].GetProperty("report").GetProperty("workloads").GetProperty("CALENDAR");
                return (c.GetProperty("imported").GetInt32(), c.GetProperty("updated").GetInt32(), c.GetProperty("failed").GetInt32());
            }

            (await Counts()).Should().Be((1, 0, 0));
            graph.RawEvents = Event("After", "v2");
            await Data(await admin.PostAsync($"/api/v1/admin/migration/batches/{batch}/run", null));
            (await Counts()).Should().Be((0, 1, 0));
            (await Db(db => db.CalendarItems.IgnoreQueryFilters().Where(x => x.UserId == target).Select(x => x.Summary).ToListAsync())).Should().Equal("After");
        }
        finally
        {
            http.Handler = null;
        }
    }

    [Fact]
    public async Task The_end_of_a_connections_secret_is_cleared_by_null_and_kept_when_not_sent()
    {
        using var admin = await Admin();
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.TenantId).SingleAsync());
        var sub = Guid.NewGuid().ToString();
        using var center = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tenant.ToString(), $"center-{sub[..6]}@bluemail.test", roles: ["Mail.Admin"]));
        var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/migration/connections", new
        {
            kind = "M365", name = "Ends " + sub[..6], directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = "s3cret", secretExpiresAt = "2027-12-01T00:00:00Z",
        }))).GetProperty("id").GetGuid();
        async Task<string?> Put(string body) =>
            (await Data(await admin.PutAsync($"/api/v1/admin/migration/connections/{id}", new StringContent(body, Encoding.UTF8, "application/json")))).GetProperty("secretExpiresAt").ToString();
        async Task<string?> Patch(string body)
        {
            var etag = (await center.GetAsync($"/blueadmin/v1/migration/connections/{id}")).Headers.ETag!.ToString();
            using var p = new HttpRequestMessage(HttpMethod.Patch, $"/blueadmin/v1/migration/connections/{id}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            p.Headers.TryAddWithoutValidation("If-Match", etag);
            return (await Data(await center.SendAsync(p))).GetProperty("secretExpiresAt").ToString();
        }

        foreach (var (name, change) in new (string, Func<string, Task<string?>>)[] { ("PUT", Put), ("PATCH", Patch) })
        {
            (await change("""{"secretExpiresAt":"2028-03-01T00:00:00Z"}""")).Should().StartWith("2028-03-01", name);
            (await change("""{"clientId":null}""")).Should().StartWith("2028-03-01", name + " without the date keeps it");
            (await change("""{"secretExpiresAt":null}""")).Should().BeEmpty(name + " with null clears it");
        }

        (await Db(db => db.AuditLogs.IgnoreQueryFilters().Where(a => a.EntityId == id.ToString() && a.Action == "migration.connection.update").Select(a => a.NewValue).ToListAsync()))
            .Should().Contain(v => v!.Contains("2028-03-01"), "the audit row names the date");
    }

    [Fact]
    public async Task Blueadmin_reaches_the_migration_with_its_contract_shape()
    {
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.TenantId).SingleAsync());
        var sub = Guid.NewGuid().ToString();
        using var center = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tenant.ToString(), $"center-{sub[..6]}@bluemail.test", roles: ["Mail.Admin"]));
        var name = "Center " + sub[..6];
        var created = await center.PostAsJsonAsync("/blueadmin/v1/migration/connections", new
        {
            kind = "M365", name, directoryId = FakeGraph.Directory, clientId = FakeGraph.App, secret = "s3cret-value",
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var conn = await Data(created);
        var id = conn.GetProperty("id").GetGuid();

        var list = await Data(await center.GetAsync("/blueadmin/v1/migration/connections"));
        list.GetProperty("items").EnumerateArray().Should().Contain(c => c.GetProperty("id").GetGuid() == id);
        list.ToString().Should().NotContain("s3cret-value");

        var noMatch = await center.PatchAsJsonAsync($"/blueadmin/v1/migration/connections/{id}", new { name = name + " 2" });
        noMatch.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        (await noMatch.Content.ReadAsStringAsync()).Should().Contain("if_match_required");
        var one = await center.GetAsync($"/blueadmin/v1/migration/connections/{id}");
        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/blueadmin/v1/migration/connections/{id}") { Content = JsonContent.Create(new { name = name + " 2" }) };
        patch.Headers.TryAddWithoutValidation("If-Match", one.Headers.ETag!.ToString());
        (await Data(await center.SendAsync(patch))).GetProperty("name").GetString().Should().Be(name + " 2");

        // BUG-757: with the same ETag at the same moment one saves, the others read again.
        var now = (await center.GetAsync($"/blueadmin/v1/migration/connections/{id}")).Headers.ETag!.ToString();
        var raced = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            using var p = new HttpRequestMessage(HttpMethod.Patch, $"/blueadmin/v1/migration/connections/{id}") { Content = JsonContent.Create(new { name = $"{name} r{i}" }) };
            p.Headers.TryAddWithoutValidation("If-Match", now);
            return (int)(await center.SendAsync(p)).StatusCode;
        })));
        raced.Order().Should().Equal(200, 412, 412, 412, 412, 412);

        var batches = await Data(await center.GetAsync("/blueadmin/v1/migration/batches"));
        batches.TryGetProperty("nextCursor", out _).Should().BeTrue();

        // P-MAIL-14: a batch keeps its connection until the batch is deleted, and a running batch cannot be deleted.
        var newBatch = await center.PostAsJsonAsync("/blueadmin/v1/migration/batches", new
        {
            connectionId = id, name = "Center batch " + sub[..6], workloads = new[] { "MAIL" },
            users = new[] { new { source = "lan@contoso.test", target = "lan@bluemail.test" } }, start = false,
        });
        newBatch.StatusCode.Should().Be(HttpStatusCode.Created, await newBatch.Content.ReadAsStringAsync());
        var batchId = (await Data(newBatch)).GetProperty("batch").GetProperty("id").GetGuid();
        (await center.DeleteAsync($"/blueadmin/v1/migration/connections/{id}")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var lan = await Db(db => db.Users.IgnoreQueryFilters().Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.Id).SingleAsync());
        await Db(async db =>
        {
            // A job the worker holds (locked for an hour, so the hosted worker leaves it alone).
            db.ImportJobs.Add(new ImportJob
            {
                Id = Guid.NewGuid(), TenantId = tenant, UserId = lan, RequestedBy = lan, BatchId = batchId, Source = ImportSource.M365, ConnectionId = id,
                Username = "lan@contoso.test", Workloads = ["MAIL"], Status = JobStatus.Running, CreatedAt = DateTimeOffset.UtcNow,
                StartedAt = DateTimeOffset.UtcNow, LockedUntil = DateTimeOffset.UtcNow.AddHours(1),
            });
            return await db.SaveChangesAsync();
        });
        var running = await center.DeleteAsync($"/blueadmin/v1/migration/batches/{batchId}");
        running.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await running.Content.ReadAsStringAsync()).Should().Contain("migration_batch_running");
        (await Data(await center.PostAsync($"/blueadmin/v1/migration/batches/{batchId}/cancel", null))).GetInt32().Should().Be(1);
        (await center.DeleteAsync($"/blueadmin/v1/migration/batches/{batchId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await center.GetAsync($"/blueadmin/v1/migration/batches/{batchId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Db(db => db.MigrationBatchUsers.CountAsync(u => u.BatchId == batchId))).Should().Be(0);
        (await Db(db => db.ImportJobs.IgnoreQueryFilters().CountAsync(j => j.BatchId == batchId))).Should().Be(1, "the person's import stays in the imports list");

        (await center.DeleteAsync($"/blueadmin/v1/migration/connections/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var audit = await Db(db => db.AuditLogs.IgnoreQueryFilters().Where(a => a.EntityId == id.ToString() || a.EntityId == batchId.ToString()).Select(a => a.Action).ToListAsync());
        audit.Should().Contain(["migration.connection.create", "migration.connection.update", "migration.connection.delete", "migration.batch.delete"]);
    }
}
