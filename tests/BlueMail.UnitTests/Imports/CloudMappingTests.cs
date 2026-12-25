using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.Calendar;
using BlueMail.Application.Features.Migration.Cloud;
using BlueMail.Domain.Mail;
using FluentAssertions;
using Xunit;

namespace BlueMail.UnitTests.Imports;

/// <summary>Moving from Microsoft 365 / Google Workspace (docs/00 D45): what the APIs give, in BlueMail's terms.</summary>
public class CloudMappingTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static readonly TimeZoneInfo Hanoi = CalendarLimits.Zone("Asia/Ho_Chi_Minh");

    [Theory]
    [InlineData("""{"pattern":{"type":"daily","interval":2},"range":{"type":"noEnd"}}""", "FREQ=DAILY;INTERVAL=2")]
    [InlineData("""{"pattern":{"type":"weekly","interval":1,"daysOfWeek":["monday","wednesday"],"firstDayOfWeek":"sunday"},"range":{"type":"numbered","numberOfOccurrences":10}}""",
        "FREQ=WEEKLY;BYDAY=MO,WE;WKST=SU;COUNT=10")]
    [InlineData("""{"pattern":{"type":"absoluteMonthly","interval":1,"dayOfMonth":15},"range":{"type":"endDate","endDate":"2027-03-31"}}""",
        "FREQ=MONTHLY;BYMONTHDAY=15;UNTIL=20270331T165959Z")]
    [InlineData("""{"pattern":{"type":"relativeMonthly","interval":1,"daysOfWeek":["tuesday"],"index":"second"},"range":{"type":"noEnd"}}""", "FREQ=MONTHLY;BYDAY=2TU")]
    [InlineData("""{"pattern":{"type":"relativeMonthly","interval":3,"daysOfWeek":["friday"],"index":"last"},"range":{"type":"noEnd"}}""", "FREQ=MONTHLY;BYDAY=-1FR;INTERVAL=3")]
    [InlineData("""{"pattern":{"type":"absoluteYearly","interval":1,"dayOfMonth":2,"month":9},"range":{"type":"noEnd"}}""", "FREQ=YEARLY;BYMONTH=9;BYMONTHDAY=2")]
    [InlineData("""{"pattern":{"type":"relativeYearly","interval":1,"daysOfWeek":["thursday"],"index":"fourth","month":11},"range":{"type":"noEnd"}}""",
        "FREQ=YEARLY;BYMONTH=11;BYDAY=4TH")]
    public void Graph_recurrence_patterns_become_rrules(string recurrence, string expected) =>
        CloudMapping.GraphRecurrence(Json(recurrence), Hanoi).Should().Be(expected);

    [Theory]
    [InlineData("""{"pattern":{"type":"absoluteMonthly","interval":1,"dayOfMonth":31}}""", "2027-01-31", "2027-02-28,2027-03-31,2027-04-30")]
    [InlineData("""{"pattern":{"type":"absoluteMonthly","interval":1,"dayOfMonth":30}}""", "2027-01-30", "2027-02-28,2027-03-30,2027-04-30")]
    [InlineData("""{"pattern":{"type":"absoluteMonthly","interval":1,"dayOfMonth":29}}""", "2028-01-29", "2028-02-29,2028-03-29,2028-04-29")]
    [InlineData("""{"pattern":{"type":"absoluteYearly","interval":1,"dayOfMonth":29,"month":2}}""", "2028-02-29", "2029-02-28,2030-02-28,2031-02-28,2032-02-29")]
    [InlineData("""{"pattern":{"type":"absoluteYearly","interval":1,"dayOfMonth":31,"month":12}}""", "2027-12-31", "2028-12-31")]
    [InlineData("""{"pattern":{"type":"relativeMonthly","interval":1,"daysOfWeek":["monday","tuesday","wednesday","thursday","friday"],"index":"last"}}""",
        "2027-01-29", "2027-02-26,2027-03-31,2027-04-30")]
    [InlineData("""{"pattern":{"type":"relativeYearly","interval":1,"daysOfWeek":["saturday","sunday"],"index":"first","month":5}}""", "2027-05-01", "2028-05-06")]
    public void Outlook_series_at_the_end_of_a_month_keep_their_days(string recurrence, string first, string next)
    {
        // BUG-710: "day 31" is the last day of shorter months in Outlook; "the last weekday" was kept as one meeting only.
        static DateTimeOffset At(string day) => new(DateTime.Parse(day + "T09:00:00", System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromHours(7));
        var rule = Application.Features.Calendar.RecurrenceRule.Parse(CloudMapping.GraphRecurrence(Json(recurrence), Hanoi));
        var expected = next.Split(',').Select(At).Prepend(At(first)).ToList();
        Recurrence.Expand(At(first), TimeSpan.FromHours(1), rule, Hanoi, At(first), expected[^1].AddHours(1)).Should().Equal(expected);
    }

    [Theory]
    [InlineData("""{"pattern":{"type":"weekly","interval":1,"daysOfWeek":[]}}""")]
    [InlineData("""{"pattern":{"type":"hourly"}}""")]
    [InlineData("""{"pattern":{"type":"weekly","daysOfWeek":["funday"]}}""")]
    public void Graph_patterns_BlueMail_cannot_expand_are_refused_not_guessed(string recurrence) =>
        CloudMapping.GraphRecurrence(Json(recurrence), Hanoi).Should().BeNull();

    [Fact]
    public void Windows_and_iana_zone_names_both_end_as_iana()
    {
        CloudMapping.Zone("SE Asia Standard Time").Should().Be("Asia/Bangkok");
        CloudMapping.Zone("Asia/Ho_Chi_Minh").Should().Be("Asia/Ho_Chi_Minh");
        CloudMapping.Zone("Not A Zone").Should().Be("UTC");
        CloudMapping.Zone(null).Should().Be("UTC");
    }

    private static (string?, IReadOnlyList<string>?) Folders(string id) => id switch
    {
        "f-news" => (null, ["Bản tin", "Công nghệ"]),
        "f-trash" => (SystemLabels.Trash, null),
        "f-junk" => (SystemLabels.Spam, null),
        _ => (null, null),
    };

    [Fact]
    public void An_outlook_rule_becomes_a_filter_query_with_its_actions()
    {
        var rule = CloudMapping.GraphRule(Json("""
            {"id":"r1","displayName":"Bản tin","sequence":2,"isEnabled":true,
             "conditions":{"fromAddresses":[{"emailAddress":{"name":"A","address":"news@vnexpress.net"}},{"emailAddress":{"address":"tin@tuoitre.vn"}}],
                           "subjectContains":["bản tin","daily"],"hasAttachments":false,"sentToAddresses":[]},
             "exceptions":{"subjectContains":["quảng cáo"]},
             "actions":{"moveToFolder":"f-news","markAsRead":true,"markImportance":"low","stopProcessingRules":true,"assignCategories":["Đọc sau"],
                        "forwardTo":[{"emailAddress":{"address":"boss@x.test"}}]}}
            """), Folders);
        rule.Unmapped.Should().BeNull();
        rule.Criteria.Should().Be("from:(news@vnexpress.net OR tin@tuoitre.vn) subject:(\"bản tin\" OR daily) -(subject:\"quảng cáo\")");
        rule.Actions.Should().BeEquivalentTo(new Application.Features.Rules.FilterActions { SkipInbox = true, MarkRead = true, Important = "NEVER", StopProcessing = true });
        rule.LabelPaths.Should().BeEquivalentTo(new[] { new[] { "Bản tin", "Công nghệ" }, new[] { "Đọc sau" } }, o => o.WithStrictOrdering());
        rule.Dropped.Should().Equal("forward_not_verified");
        rule.Enabled.Should().BeTrue();
    }

    [Fact]
    public void A_rule_that_forwards_and_deletes_comes_switched_off_without_its_forward()
    {
        // BUG-692: the forward was left out and the rule went on deleting: the mail reached nobody.
        var outlook = CloudMapping.GraphRule(Json("""
            {"id":"r","isEnabled":true,"conditions":{"senderContains":["shop"]},"actions":{"redirectTo":[{"emailAddress":{"address":"boss@x.test"}}],"delete":true}}
            """), Folders);
        (outlook.Unmapped, outlook.Actions.Trash, outlook.Enabled).Should().Be((null, true, false));
        outlook.Dropped.Should().Equal("forward_not_verified", "forward_rule_off");
        var gmail = CloudMapping.GmailFilter(Json("""{"id":"f","criteria":{"from":"shop@x.test"},"action":{"removeLabelIds":["INBOX"],"forward":"x@y.test"}}"""), _ => null);
        (gmail.Actions.SkipInbox, gmail.Enabled).Should().Be((true, false));
        gmail.Dropped.Should().Equal("forward_not_verified", "forward_rule_off");
    }

    [Fact]
    public void A_rule_that_moves_mail_to_the_archive_archives_it()
    {
        // BUG-697: reported as "the folder is gone", and the rule was not carried over.
        var rule = CloudMapping.GraphRule(Json("""{"id":"r","conditions":{"senderContains":["shop"]},"actions":{"moveToFolder":"f-archive"}}"""), _ => (CloudMapping.Archive, null));
        (rule.Unmapped, rule.Actions.SkipInbox, rule.Enabled).Should().Be((null, true, true));
        rule.Dropped.Should().BeEmpty();
    }

    [Fact]
    public void A_rule_that_copies_mail_to_deleted_items_does_not_delete_it()
    {
        // BUG-714: a copy leaves the message in the Inbox; carried over, the rule moved it to the Trash.
        MigratedRule Rule(string actions) => CloudMapping.GraphRule(Json($$"""{"id":"r","conditions":{"senderContains":["shop"]},"actions":{{actions}} }"""), _ => (SystemLabels.Trash, null));
        var both = Rule("""{"copyToFolder":"f-trash","markAsRead":true}""");
        (both.Unmapped, both.Actions.Trash, both.Actions.MarkRead).Should().Be((null, false, true));
        both.Dropped.Should().Equal("folder_trash");
        Rule("""{"copyToFolder":"f-trash"}""").Unmapped.Should().Be("folder_trash");
        Rule("""{"moveToFolder":"f-trash"}""").Actions.Trash.Should().BeTrue();
    }

    [Fact]
    public void Any_exception_of_an_outlook_rule_keeps_it_from_the_message()
    {
        // BUG-433: written as "not all of them", a rule that deletes took the mail its owner had excepted.
        var rule = CloudMapping.GraphRule(Json("""
            {"id":"r","conditions":{"senderContains":["shop"],"subjectContains":["OR"]},
             "exceptions":{"subjectContains":["invoice"],"fromAddresses":[{"emailAddress":{"address":"boss@x.test"}}]},"actions":{"delete":true}}
            """), Folders);
        rule.Criteria.Should().Be("from:shop subject:\"OR\" -(subject:invoice OR from:boss@x.test)");
    }

    [Theory]
    [InlineData("""{"senderContains":["shop"],"subjectContains":[" "]}""", "{}", "condition_subjectContains")]
    [InlineData("""{"senderContains":["shop"]}""", """{"fromAddresses":[{"emailAddress":{"name":"Boss"}}]}""", "condition_fromAddresses")]
    [InlineData("""{"senderContains":["shop"]}""", """{"subjectContains":["invoice","\""]}""", "condition_subjectContains")]
    public void Outlook_conditions_with_a_value_that_cannot_be_read_are_reported_not_left_out(string conditions, string exceptions, string why) =>
        CloudMapping.GraphRule(Json($$$"""{"id":"r","conditions":{{{conditions}}},"exceptions":{{{exceptions}}},"actions":{"delete":true}}"""), Folders).Unmapped.Should().Be(why);

    [Fact]
    public void Outlook_rules_with_conditions_or_folders_BlueMail_has_no_word_for_are_reported()
    {
        CloudMapping.GraphRule(Json("""{"id":"r","conditions":{"isMeetingRequest":true},"actions":{"delete":true}}"""), Folders).Unmapped
            .Should().Be("condition_isMeetingRequest");
        CloudMapping.GraphRule(Json("""{"id":"r","conditions":{},"actions":{"markAsRead":true}}"""), Folders).Unmapped.Should().Be("rule_no_condition");
        CloudMapping.GraphRule(Json("""{"id":"r","conditions":{"senderContains":["x"]},"actions":{"moveToFolder":"f-junk"}}"""), Folders).Unmapped.Should().Be("folder_spam");
        CloudMapping.GraphRule(Json("""{"id":"r","hasError":true,"conditions":{"senderContains":["x"]},"actions":{"delete":true}}"""), Folders).Unmapped
            .Should().Be("rule_has_error");

        var permanent = CloudMapping.GraphRule(Json("""{"id":"r","isEnabled":false,"conditions":{"senderContains":["spam co"]},"actions":{"permanentDelete":true}}"""), Folders);
        permanent.Unmapped.Should().BeNull();
        (permanent.Criteria, permanent.Actions.Trash, permanent.Enabled).Should().Be(("from:\"spam co\"", true, false), "to the Trash, never deleted for good by a rule");
        permanent.Dropped.Should().Equal("permanent_delete");
    }

    [Fact]
    public void A_gmail_filter_becomes_a_filter_with_its_labels_and_actions()
    {
        IReadOnlyList<string>? Labels(string id) => id == "Label_7" ? ["Khách hàng", "VIP"] : null;
        var rule = CloudMapping.GmailFilter(Json("""
            {"id":"f1","criteria":{"from":"ceo@khach.vn","query":"hợp đồng OR báo giá","negatedQuery":"nháp","hasAttachment":true,"size":1000000,"sizeComparison":"larger"},
             "action":{"addLabelIds":["Label_7","STARRED","CATEGORY_UPDATES","Label_404"],"removeLabelIds":["INBOX","UNREAD"],"forward":"x@y.test"}}
            """), Labels);
        rule.Unmapped.Should().BeNull();
        rule.Criteria.Should().Be("from:(ceo@khach.vn) (hợp đồng OR báo giá) -(nháp) has:attachment larger:1000000");
        rule.Actions.Should().BeEquivalentTo(new Application.Features.Rules.FilterActions { Star = true, Category = "UPDATES", SkipInbox = true, MarkRead = true });
        rule.LabelPaths.Should().BeEquivalentTo(new[] { new[] { "Khách hàng", "VIP" } });
        rule.Dropped.Should().Equal("label_unknown", "forward_not_verified");
        CloudMapping.GmailFilter(Json("""{"id":"f2","criteria":{},"action":{"addLabelIds":["STARRED"]}}"""), Labels).Unmapped.Should().Be("rule_no_condition");
    }

    [Fact]
    public void Gmail_label_ids_become_system_labels_paths_and_the_read_state()
    {
        var (system, user, seen) = CloudMapping.GmailLabels(["INBOX", "UNREAD", "IMPORTANT", "CATEGORY_SOCIAL", "Label_1", "Label_9", "SENT"],
            id => id == "Label_1" ? ["Dự án", "Q4"] : null);
        system.Should().Equal(SystemLabels.Inbox, SystemLabels.Important, SystemLabels.Sent);
        user.Should().BeEquivalentTo(new[] { new[] { "Dự án", "Q4" } });
        seen.Should().BeFalse();
    }

    [Fact]
    public void Google_exdate_lines_in_every_form()
    {
        GoogleSource.ExDates("EXDATE;TZID=Asia/Ho_Chi_Minh:20261210T090000,20261217T090000", "UTC").Should()
            .Equal(new DateTimeOffset(2026, 12, 10, 2, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 17, 2, 0, 0, TimeSpan.Zero));
        GoogleSource.ExDates("EXDATE:20261210T020000Z", "UTC").Should().Equal(new DateTimeOffset(2026, 12, 10, 2, 0, 0, TimeSpan.Zero));
        GoogleSource.ExDates("EXDATE;VALUE=DATE:20261224", "UTC").Should().Equal(new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Google_page_tokens_replace_the_previous_one()
    {
        GoogleSource.PageToken("https://g/v1/x?maxResults=5", "a b").Should().Be("https://g/v1/x?maxResults=5&pageToken=a%20b");
        GoogleSource.PageToken("https://g/v1/x?maxResults=5&pageToken=old", "new").Should().Be("https://g/v1/x?maxResults=5&pageToken=new");
    }

    [Fact]
    public void The_google_assertion_is_an_rs256_jwt_for_the_person_with_read_only_scopes()
    {
        using var rsa = RSA.Create(2048);
        var jwt = CloudHttp.GoogleAssertion("mover@proj.iam.gserviceaccount.com", rsa.ExportPkcs8PrivateKeyPem(), "anna@acme.test", "https://oauth2.googleapis.com/token",
            DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        var parts = jwt.Split('.');
        static byte[] B64(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '='));
        rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), B64(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).Should().BeTrue();
        using var claims = JsonDocument.Parse(B64(parts[1]));
        var c = claims.RootElement;
        (c.GetProperty("iss").GetString(), c.GetProperty("sub").GetString(), c.GetProperty("aud").GetString(), c.GetProperty("exp").GetInt64() - c.GetProperty("iat").GetInt64())
            .Should().Be(("mover@proj.iam.gserviceaccount.com", "anna@acme.test", "https://oauth2.googleapis.com/token", 3600L));
        c.GetProperty("scope").GetString()!.Split(' ').Should().OnlyContain(s => s.EndsWith(".readonly", StringComparison.Ordinal));
    }

    [Fact]
    public void Graph_answers_and_availability()
    {
        CloudMapping.GraphResponse("tentativelyAccepted").Should().Be("TENTATIVE");
        CloudMapping.GraphResponse("none").Should().Be("NEEDS-ACTION");
        CloudMapping.GraphShowAs("oof").Should().Be(ShowAs.OutOfOffice);
        CloudMapping.GraphShowAs("workingElsewhere").Should().Be(ShowAs.WorkingElsewhere);
        CloudMapping.GoogleResponse("declined").Should().Be("DECLINED");
    }

    [Fact]
    public void Outlook_category_and_google_event_colours_map_to_a_blueMail_colour()
    {
        // Every Outlook preset (0..24) and Google colorId (1..11) gives one of the calendar's own colours; others give none.
        var outlook = Enumerable.Range(0, 25).Select(i => CloudMapping.OutlookColor("preset" + i)).ToList();
        var google = Enumerable.Range(1, 11).Select(i => CloudMapping.GoogleColor(i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList();
        outlook.Concat(google).Should().AllSatisfy(c => BlueMail.Application.Features.Calendar.CalendarLimits.Colors.Should().Contain(c));
        (CloudMapping.OutlookColor("preset0"), CloudMapping.OutlookColor("preset7"), CloudMapping.OutlookColor("preset4")).Should().Be(("red", "blue", "green"));
        (CloudMapping.GoogleColor("11"), CloudMapping.GoogleColor("9"), CloudMapping.GoogleColor("7")).Should().Be(("red", "blue", "teal"));
        new[] { CloudMapping.OutlookColor("none"), CloudMapping.OutlookColor("preset25"), CloudMapping.OutlookColor(null), CloudMapping.GoogleColor("0"), CloudMapping.GoogleColor("12") }
            .Should().AllSatisfy(c => c.Should().BeNull());
    }
}
