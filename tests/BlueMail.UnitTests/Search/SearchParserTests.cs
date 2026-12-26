using BlueMail.MailStore;
using BlueMail.MailStore.Search;
using BlueMail.Mime;

namespace BlueMail.UnitTests.Search;

public class SearchParserTests
{
    private static readonly TimeZoneInfo Hcm = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);
    private static SearchNode P(string q) => SearchParser.Parse(q, new SearchContext(Hcm, Now))!;

    private static string Fail(string q)
    {
        var act = () => SearchParser.Parse(q, new SearchContext(Hcm, Now));
        return act.Should().Throw<SearchSyntaxException>().Which.Code;
    }

    [Fact]
    public void Empty_query_is_no_search() => SearchParser.Parse("   ", SearchContext.Utc()).Should().BeNull();

    [Fact]
    public void Words_are_anded_or_binds_looser_and_minus_negates()
    {
        P("hop dong").Should().BeOfType<AndNode>().Which.Items.Should().Equal(new TextNode("hop", false), new TextNode("dong", false));
        var or = (OrNode)P("hop dong OR bao gia -nhap");
        or.Items.Should().HaveCount(2);
        ((AndNode)or.Items[1]).Items[^1].Should().BeOfType<NotNode>().Which.Item.Should().Be(new TextNode("nhap", false));
    }

    [Fact]
    public void Phrases_braces_and_parentheses()
    {
        P("\"hợp đồng\"").Should().Be(new TextNode("hợp đồng", true));
        P("{a b c}").Should().BeOfType<OrNode>().Which.Items.Should().HaveCount(3);
        P("(a OR b) c").Should().BeOfType<AndNode>().Which.Items[0].Should().BeOfType<OrNode>();
        P("e-mail").Should().Be(new TextNode("e-mail", false), "a dash inside a word is not a negation");
        P("a AND b").Should().BeOfType<AndNode>();
    }

    [Theory]
    [InlineData("from:an@acme.vn", AddressField.From)]
    [InlineData("to:lan", AddressField.To)]
    [InlineData("cc:minh", AddressField.Cc)]
    [InlineData("bcc:hoa", AddressField.Bcc)]
    [InlineData("deliveredto:sales@bluemail.test", AddressField.DeliveredTo)]
    public void Address_operators(string q, AddressField field) =>
        P(q).Should().BeOfType<AddressNode>().Which.Field.Should().Be(field);

    /// <summary>"OR" was searched as a word: a filter "{from:a OR from:b}" took every message with "or" in it.</summary>
    [Theory]
    [InlineData("{from:an@acme.vn OR from:lan@acme.vn}", "{from:an@acme.vn from:lan@acme.vn}")]
    [InlineData("{a | b OR c}", "{a b c}")]
    [InlineData("subject:{hop OR dong}", "subject:{hop dong}")]
    public void Or_inside_braces_is_the_or_they_mean(string q, string same) => P(q).Should().BeEquivalentTo(P(same), o => o.RespectingRuntimeTypes());

    [Theory]
    [InlineData("{OR a}", "dangling_or")]
    [InlineData("{a OR}", "dangling_or")]
    [InlineData("{a OR OR b}", "dangling_or")]
    [InlineData("{a AND b}", "unexpected_token")]
    public void Joining_words_out_of_place_in_braces_are_named(string q, string code) => Fail(q).Should().Be(code);

    [Fact]
    public void Me_is_the_searchers_addresses()
    {
        P("from:me").Should().Be(new AddressNode(AddressField.From, "", true));
        P("FROM:Me").Should().Be(new AddressNode(AddressField.From, "", true), "operators and me are case-insensitive");
    }

    [Fact]
    public void Field_operators_take_quotes_and_groups()
    {
        P("subject:\"hợp đồng\"").Should().Be(new FieldNode(TextField.Subject, "hợp đồng"));
        P("subject:(bao gia)").Should().BeOfType<AndNode>().Which.Items.Should().AllBeOfType<FieldNode>();
        P("from:(an OR binh)").Should().BeOfType<OrNode>().Which.Items.Should().AllBeOfType<AddressNode>();
        P("filename:pdf").Should().Be(new FieldNode(TextField.FileName, "pdf"));
        P("list:news.acme.vn").Should().Be(new FieldNode(TextField.List, "news.acme.vn"));
        P("rfc822msgid:<abc@x>").Should().Be(new MessageIdNode("abc@x"));
    }

    [Fact]
    public void Where_state_and_has()
    {
        P("in:inbox").Should().Be(new InNode("INBOX"));
        P("in:anywhere").Should().Be(new InNode(InNode.Anywhere));
        P("in:du-an").Should().Be(new LabelNode("du-an"), "in:<label> works like label:");
        P("label:du-an").Should().Be(new LabelNode("du-an"));
        P("category:promotions").Should().Be(new InNode("CATEGORY_PROMOTIONS"));
        P("is:unread").Should().Be(new IsNode(MessageState.Unread));
        P("is:muted").Should().Be(new IsNode(MessageState.Muted));
        P("has:attachment").Should().Be(new HasNode(HasWhat.Attachment));
        P("has:nouserlabels").Should().Be(new HasNode(HasWhat.NoUserLabels));
    }

    [Fact]
    public void Dates_are_local_midnight_and_periods_relative_to_now()
    {
        P("after:2026/01/01").Should().Be(new DateNode(true, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(7))));
        P("before:2026-02-03").Should().Be(new DateNode(false, new DateTimeOffset(2026, 2, 3, 0, 0, 0, TimeSpan.FromHours(7))));
        P("older:2026/1/5").Should().BeOfType<DateNode>().Which.After.Should().BeFalse();
        P("after:1767225600").Should().Be(new DateNode(true, DateTimeOffset.FromUnixTimeSeconds(1767225600)));
        P("newer_than:7d").Should().Be(new DateNode(true, Now.AddDays(-7)));
        P("older_than:1y").Should().Be(new DateNode(false, Now.AddYears(-1)));
        P("newer_than:2m").Should().Be(new DateNode(true, Now.AddMonths(-2)));
    }

    [Fact]
    public void Sizes()
    {
        P("larger:10M").Should().Be(new SizeNode(true, 10L << 20));
        P("size:2048").Should().Be(new SizeNode(true, 2048));
        P("smaller:500K").Should().Be(new SizeNode(false, 500L << 10));
        P("larger:1GB").Should().Be(new SizeNode(true, 1L << 30));
    }

    [Fact]
    public void Unknown_prefix_is_just_a_word() => P("10:30").Should().Be(new TextNode("10:30", false));

    [Theory]
    [InlineData("\"hợp đồng", "unterminated_quote")]
    [InlineData("(a b", "unbalanced_parenthesis")]
    [InlineData("a b)", "unbalanced_parenthesis")]
    [InlineData("{a b", "unbalanced_brace")]
    [InlineData("a }", "unbalanced_brace")]
    [InlineData("from:", "missing_value")]
    [InlineData("from: an", "missing_value")]
    [InlineData("subject:\"\"", "missing_value")]
    [InlineData("is:green", "invalid_value")]
    [InlineData("has:drive", "invalid_value")]
    [InlineData("category:news", "invalid_value")]
    [InlineData("after:2026/13/01", "invalid_date")]
    [InlineData("after:2026/02/30", "invalid_date")]
    [InlineData("before:yesterday", "invalid_date")]
    [InlineData("newer_than:7w", "invalid_period")]
    [InlineData("older_than:d", "invalid_period")]
    [InlineData("larger:ten", "invalid_size")]
    [InlineData("a OR", "dangling_or")]
    [InlineData("OR a", "dangling_or")]
    [InlineData("a OR OR b", "dangling_or")]
    [InlineData("AND a", "dangling_and")]
    [InlineData("()", "empty_group")]
    [InlineData("{}", "empty_group")]
    [InlineData("\"  \"", "empty_phrase")]
    [InlineData("after:2026/03/01 before:2026/02/01", "date_range_reversed")]
    [InlineData("newer_than:1d older_than:7d", "date_range_reversed")]
    [InlineData("subject:(from:a)", "operator_inside_operator")]
    public void Broken_queries_say_why(string q, string code) => Fail(q).Should().Be(code);

    [Fact]
    public void Deep_nesting_and_long_queries_are_refused()
    {
        Fail(new string('(', 30) + "a" + new string(')', 30)).Should().Be("too_deep");
        Fail(new string('a', SearchParser.MaxLength + 1)).Should().Be("query_too_long");
    }

    [Fact]
    public void Spam_and_trash_are_hidden_unless_named()
    {
        SearchParser.LooksInSpamOrTrash(P("hop dong")).Should().BeFalse();
        SearchParser.LooksInSpamOrTrash(P("in:spam lottery")).Should().BeTrue();
        SearchParser.LooksInSpamOrTrash(P("in:anywhere")).Should().BeTrue();
        SearchParser.LooksInSpamOrTrash(P("-in:trash")).Should().BeFalse();
    }
}

public class SearchMatcherTests
{
    private static readonly SearchMatcher M = new(LatinTextFolder.Instance, ["minh@bluemail.test"]);

    private static SearchSubject Msg() => new()
    {
        Subject = "Hợp đồng số 12 - Báo giá",
        From = new MailboxAddress("Nguyễn Văn An", "an@acme.vn"),
        To = [new MailboxAddress("Minh", "minh@bluemail.test")],
        Cc = [new MailboxAddress(null, "hoa@bluemail.test")],
        DeliveredTo = ["minh@bluemail.test"],
        FileNames = ["BaoCao_Q4.xlsx"],
        HasAttachments = true,
        ListId = "news.acme.vn",
        RfcMessageId = "abc@acme.vn",
        ReceivedAt = new DateTimeOffset(2026, 11, 20, 3, 0, 0, TimeSpan.Zero),
        Size = 3 << 20,
        SystemLabels = ["INBOX", "CATEGORY_PRIMARY"],
        UserLabels = ["Dự án/Q4"],
        IndexSubject = SearchText.Prepare("Hợp đồng số 12 - Báo giá"),
        IndexPeople = SearchText.Prepare("Nguyễn Văn An an@acme.vn an acme vn Minh minh@bluemail.test"),
        IndexFiles = SearchText.Prepare("BaoCao_Q4.xlsx"),
        IndexBody = SearchText.Prepare("Kính gửi anh Minh, bên em gửi báo giá và hợp đồng. 合同已经签署"),
    };

    [Theory]
    [InlineData("***", true, false)]
    [InlineData("🎉 !!", true, false)]
    [InlineData("(from:a OR ***)", true, false)]
    [InlineData("--***", false, false)] // not "-***": finds nothing, harmless
    [InlineData("hop dong ***", false, false)]
    [InlineData("-***", false, false)]
    [InlineData("合同", false, false)]
    [InlineData("subject:***", false, false)] // looked for as it is written
    [InlineData("in:anywhere", false, false)] // said on purpose
    [InlineData("-(from:a to:me)", false, true)]
    [InlineData("{cc:me from:b}", false, true)]
    public void A_standing_rule_must_look_for_something(string q, bool nothing, bool me)
    {
        var node = SearchParser.Parse(q, SearchContext.Utc())!;
        (SearchChecks.LooksForNothing(node), SearchChecks.UsesMe(node)).Should().Be((nothing, me));
    }

    private static bool Is(string q) => M.Matches(SearchParser.Parse(q, new SearchContext(TimeZoneInfo.Utc, new DateTimeOffset(2026, 11, 23, 0, 0, 0, TimeSpan.Zero)))!, Msg());

    [Theory]
    [InlineData("hop dong", true)]
    [InlineData("HỢP ĐỒNG", true)]
    [InlineData("\"bao gia va hop dong\"", true)]
    [InlineData("\"hop dong bao gia\"", false)]
    [InlineData("签署", true)]
    [InlineData("合", true)]
    [InlineData("猫", false)]
    [InlineData("hop -dong", false)]
    [InlineData("hop OR khong", true)]
    [InlineData("{khong co gi}", false)]
    [InlineData("from:an@acme", true)]
    [InlineData("from:nguyen", true)]
    [InlineData("from:me", false)]
    [InlineData("to:me", true)]
    [InlineData("cc:hoa", true)]
    [InlineData("bcc:hoa", false)]
    [InlineData("deliveredto:me", true)]
    [InlineData("subject:\"bao gia\"", true)]
    [InlineData("subject:(hop gia)", true)]
    [InlineData("filename:xlsx", true)]
    [InlineData("filename:pdf", false)]
    [InlineData("list:acme", true)]
    [InlineData("rfc822msgid:abc@acme.vn", true)]
    [InlineData("label:du-an-q4", true)]
    [InlineData("label:Dự-án/Q4", true)]
    [InlineData("in:inbox", true)]
    [InlineData("in:spam", false)]
    [InlineData("category:primary", true)]
    [InlineData("is:unread", true)]
    [InlineData("is:starred", false)]
    [InlineData("has:attachment", true)]
    [InlineData("has:userlabels", true)]
    [InlineData("has:nouserlabels", false)]
    [InlineData("after:2026/11/20 before:2026/11/21", true)]
    [InlineData("after:2026/11/21", false)]
    [InlineData("newer_than:7d", true)]
    [InlineData("older_than:1d", true)]
    [InlineData("larger:2M", true)]
    [InlineData("smaller:2M", false)]
    public void Operators_match_like_search(string q, bool expected) => Is(q).Should().Be(expected, q);

    [Theory]
    [InlineData(new[] { "INBOX", "CATEGORY_PRIMARY" }, true)]
    [InlineData(new[] { "INBOX" }, true)] // imported or moved back to the inbox: no tab label, so Primary
    [InlineData(new[] { "INBOX", "CATEGORY_SOCIAL" }, false)]
    [InlineData(new[] { "INBOX", "CATEGORY_FORUMS" }, false)]
    [InlineData(new[] { "INBOX", "CATEGORY_PRIMARY", "CATEGORY_SOCIAL" }, false)] // one tab per message, as Gmail: the other one
    public void Primary_is_also_mail_in_no_other_category(string[] labels, bool expected)
    {
        var query = SearchParser.Parse("category:primary", new SearchContext(TimeZoneInfo.Utc, DateTimeOffset.UtcNow))!;
        M.Matches(query, Msg() with { SystemLabels = labels }).Should().Be(expected);
        M.Matches(SearchParser.Parse("category:social", new SearchContext(TimeZoneInfo.Utc, DateTimeOffset.UtcNow))!, Msg() with { SystemLabels = labels })
            .Should().Be(labels.Contains("CATEGORY_SOCIAL"));
    }

    [Fact]
    public void System_labels_joined_by_or_are_one_lookup_in_sql()
    {
        // The Primary tab is the most opened list: "no other tab" must be one NOT EXISTS (an anti-join), not a probe per label (BUG-148).
        var (sql, _) = SearchSql.Translate(SearchParser.Parse("category:primary", new SearchContext(TimeZoneInfo.Utc, DateTimeOffset.UtcNow))!, []);
        System.Text.RegularExpressions.Regex.Count(sql, "EXISTS").Should().Be(1);
        sql.Should().StartWith("NOT EXISTS").And.Contain("IN ('CATEGORY_SOCIAL', 'CATEGORY_PROMOTIONS', 'CATEGORY_UPDATES', 'CATEGORY_FORUMS')");
        SearchSql.Translate(SearchParser.Parse("in:inbox OR subject:x", new SearchContext(TimeZoneInfo.Utc, DateTimeOffset.UtcNow))!, []).Sql
            .Should().Contain(" OR ");
    }

    [Fact]
    public void Latin_folder_removes_vietnamese_marks_but_not_kana_voicing()
    {
        LatinTextFolder.Instance.Fold("Đường Hợp Đồng").Should().Be("duong hop dong");
        LatinTextFolder.Instance.Fold("ガギ").Should().Be("ガギ");
        LatinTextFolder.Instance.Fold("Straße Łódź").Should().Be("strasse lodz");
    }
}

public class SearchErrorCodeListTests
{
    [Fact]
    public void The_published_code_list_covers_every_code_the_parser_raises()
    {
        var source = File.ReadAllText(Path.Combine(BlueMail.UnitTests.Conventions.Repo.Root, "src", "BlueMail.MailStore", "Search", "SearchQuery.cs"));
        var raised = System.Text.RegularExpressions.Regex.Matches(source, @"SearchSyntaxException\(""([a-z_]+)""").Select(m => m.Groups[1].Value).ToHashSet();
        raised.Should().BeSubsetOf(SearchParser.ErrorCodes);
    }
}
