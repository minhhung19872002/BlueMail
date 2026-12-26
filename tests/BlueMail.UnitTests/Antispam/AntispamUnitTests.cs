using System.Net;
using BlueMail.Antispam;
using BlueMail.Application.Features.Antispam;

namespace BlueMail.UnitTests.Antispam;

public class TokenizerTests
{
    [Fact]
    public void Latin_words_get_accent_free_twins_cjk_and_thai_become_bigrams()
    {
        Tokenizer.Tokens("Khuyến mãi lớn").Should().Contain(["khuyến", "khuyen", "mãi", "mai", "lớn", "lon"]);
        Tokenizer.Tokens("合同已经签署").Should().Equal("合同", "同已", "已经", "经签", "签署");
        Tokenizer.Tokens("สวัสดีครับ").Should().NotBeEmpty();
        Tokenizer.Tokens("Re: Đơn hàng", "subj:").Should().Contain(["subj:re", "subj:đơn", "subj:don", "subj:hàng", "subj:hang"]);
        Tokenizer.Tokens("a " + new string('x', 200)).Should().Contain("skip:200", "very long words keep only their length class");
    }

    [Fact]
    public void Token_ids_are_stable()
    {
        Tokenizer.Id("khuyen").Should().Be(Tokenizer.Id("khuyen"));
        Tokenizer.Id("khuyen").Should().NotBe(Tokenizer.Id("khuyến"));
    }
}

public class BayesTests
{
    private static InMemoryBayesModel Trained(BayesScope scope = BayesScope.Global)
    {
        var m = new InMemoryBayesModel(scope);
        for (var i = 0; i < 30; i++)
        {
            m.Learn(Tokenizer.Tokens($"win free prize lottery claim now {i}").ToList(), spam: true);
            m.Learn(Tokenizer.Tokens($"meeting agenda project report budget {i}").ToList(), spam: false);
        }

        return m;
    }

    [Fact]
    public void Learned_words_move_the_probability_and_untrained_models_say_nothing()
    {
        var m = Trained();
        Bayes.Classify(Tokenizer.Tokens("claim your free prize now").ToList(), [m])!.Probability.Should().BeGreaterThan(0.95);
        Bayes.Classify(Tokenizer.Tokens("project meeting report").ToList(), [m])!.Probability.Should().BeLessThan(0.05);
        Bayes.Classify(Tokenizer.Tokens("completely unknown words").ToList(), [m]).Should().BeNull("no evidence");
        Bayes.Classify(Tokenizer.Tokens("free prize").ToList(), [new InMemoryBayesModel(BayesScope.User)]).Should().BeNull("an empty model is not used");
    }

    [Fact]
    public void A_users_model_outweighs_the_global_one()
    {
        var global = Trained();
        var user = new InMemoryBayesModel(BayesScope.User);
        for (var i = 0; i < 30; i++)
        {
            // This user wants lottery newsletters.
            user.Learn(Tokenizer.Tokens($"lottery prize results newsletter {i}").ToList(), spam: false);
            user.Learn(Tokenizer.Tokens($"cheap pills pharmacy {i}").ToList(), spam: true);
        }

        var tokens = Tokenizer.Tokens("lottery prize results").ToList();
        Bayes.Classify(tokens, [global])!.Probability.Should().BeGreaterThan(0.9);
        Bayes.Classify(tokens, [global, user])!.Probability.Should().BeLessThan(0.5);
    }

    [Fact]
    public void Chi_square_tail_matches_known_values()
    {
        Bayes.ChiSquareQ(0, 4).Should().BeApproximately(1.0, 1e-9);
        Bayes.ChiSquareQ(9.488, 4).Should().BeApproximately(0.05, 1e-3);   // table value: chi2(0.95, 4) = 9.488
        Bayes.ChiSquareQ(23.209, 10).Should().BeApproximately(0.01, 1e-3); // chi2(0.99, 10) = 23.209
    }
}

public class SpamRuleTests
{
    private static SpamInput Clean() => new()
    {
        RemoteIp = IPAddress.Parse("203.0.113.10"),
        Helo = "mail.partner.example",
        ReverseDns = "mail.partner.example",
        Spf = "pass",
        Dkim = [("pass", "partner.example")],
        Dmarc = "pass",
        FromAddress = "an@partner.example",
        FromName = "Nguyễn Văn An",
        Subject = "Báo giá tháng 11",
        Date = DateTimeOffset.UtcNow,
        HasMessageId = true,
        TextBody = "Chào chị, em gửi báo giá.",
        OurDomains = ["bluemail.test"],
        OurHostname = "mx.bluemail.test",
    };

    [Fact]
    public void A_normal_business_message_scores_low()
    {
        SpamRules.Score(Clean(), null).Score.Should().BeLessThan(0);
    }

    [Fact]
    public void One_authentication_failure_alone_is_not_spam()
    {
        SpamRules.Score(Clean() with { Spf = "fail", Dkim = [], Dmarc = "none" }, null).Score.Should().BeLessThan(5, "false positives hurt more than missed spam");
    }

    [Theory]
    [InlineData("[198.51.100.1]", "HELO_IP_MISMATCH")]
    [InlineData("localhost", "HELO_NO_DOT")]
    [InlineData("bluemail.test", "HELO_FORGED_OURS")]
    public void Helo_checks(string helo, string code) =>
        SpamRules.Score(Clean() with { Helo = helo }, null).Hits.Select(h => h.Code).Should().Contain(code);

    [Fact]
    public void Look_alike_and_spoofing_signals()
    {
        var hits = SpamRules.Score(Clean() with
        {
            FromAddress = "it@bluemaiI.test", FromName = "paypal.com Support", ReplyTo = "claims@gmail.com",
            Links = [("http://192.0.2.7/login", "https://www.paypal.com/account")],
            Subject = "Your password expires today",
        }, null).Hits.Select(h => h.Code).ToList();
        hits.Should().Contain(["FROM_LOOKALIKE_DOMAIN", "FROM_NAME_SPOOFS_DOMAIN", "REPLYTO_FREEMAIL", "LINK_TEXT_MISMATCH", "URL_IP_LITERAL", "PHISHING_PHRASE"]);
    }

    [Theory]
    [InlineData("giamdoc@bluemail.test", "none", "none", true)]
    [InlineData("giamdoc@hn.bluemail.test", "fail", "none", true)]
    [InlineData("giamdoc@bluemail.test", "pass", "none", false)]
    [InlineData("giamdoc@bluemail.test", "fail", "pass", true)] // anyone can seal an ARC chain with their own domain (BUG-202)
    [InlineData("an@partner.example", "none", "none", false)]
    public void Our_own_domain_from_outside_must_prove_itself(string from, string dmarc, string arc, bool flagged)
    {
        // BUG-191: "the director writes" from outside, in the name of a domain hosted here, without DMARC.
        var hits = SpamRules.Score(Clean() with { FromAddress = from, Dmarc = dmarc, Arc = arc, OurDomains = ["BlueMail.test"] }, null).Hits.Select(h => h.Code);
        if (flagged)
        {
            hits.Should().Contain("FROM_OWN_DOMAIN_UNVERIFIED");
        }
        else
        {
            hits.Should().NotContain("FROM_OWN_DOMAIN_UNVERIFIED");
        }
    }

    /// <summary>BUG-743: a colleague at the other mail system of a shared domain (no DMARC record, SPF or DKIM of the domain passed) was a forger.</summary>
    [Theory]
    [InlineData("none", true, null, false)]
    [InlineData("none", false, "bluemail.test", false)]
    [InlineData("none", false, "onmicrosoft.example", true)]
    [InlineData("fail", true, "bluemail.test", true)] // the domain's own policy says no
    public void A_colleague_at_another_mail_system_is_proven_by_spf_or_dkim_of_the_domain(string dmarc, bool aligned, string? dkim, bool flagged)
    {
        var hits = SpamRules.Score(Clean() with
        {
            FromAddress = "an@bluemail.test", Dmarc = dmarc, FromAligned = aligned, Dkim = dkim is null ? [] : [("pass", dkim)], OurDomains = ["bluemail.test"], SenderKnown = true,
        }, null).Hits.Select(h => h.Code).ToList();
        hits.Contains("FROM_OWN_DOMAIN_UNVERIFIED").Should().Be(flagged);
        hits.Contains("SENDER_KNOWN").Should().Be(!flagged);
    }

    /// <summary>
    /// BUG-418: "the recipient wrote to this address" is about the address, which anyone can put in From: a forged colleague (own domain,
    /// DMARC fail) got -3 that undid the own-domain penalty and reached the inbox. Only a proven From earns the reputation.
    /// </summary>
    [Theory]
    [InlineData("pass", "none", null, true)]
    [InlineData("none", "pass", "partner.example", true)]   // no DMARC record, DKIM of the From's own domain
    [InlineData("none", "pass", "mail.partner.example", false)] // a subdomain's signature does not prove the parent
    [InlineData("none", "pass", "other.example", false)]
    [InlineData("none", "none", null, false)]
    [InlineData("fail", "pass", "partner.example", false)]
    public void Reputation_goes_only_to_a_proven_sender(string dmarc, string dkim, string? dkimDomain, bool rewarded) =>
        SpamRules.Score(Clean() with { SenderKnown = true, Dmarc = dmarc, Dkim = dkimDomain is null ? [] : [(dkim, dkimDomain)] }, null)
            .Hits.Any(h => h.Code == "SENDER_KNOWN").Should().Be(rewarded);

    [Fact]
    public void Known_correspondent_gets_reputation_and_first_seen_domain_gets_no_auth_discount()
    {
        SpamRules.Score(Clean() with { SenderKnown = true }, null).Hits.Should().Contain(h => h.Code == "SENDER_KNOWN" && h.Score < 0);
        var fresh = SpamRules.Score(Clean() with { SenderDomainFirstSeen = true }, null).Hits.Select(h => h.Code).ToList();
        fresh.Should().NotContain(["DMARC_PASS", "DKIM_VALID_ALIGNED"]).And.Contain("SENDER_DOMAIN_NEW");
    }

    [Theory]
    [InlineData("report.pdf", "https://contoso.sharepoint.example/:b:/g/x", false)]
    [InlineData("Báo-giá.xlsx", "https://drive.partner.example/d/1", false)]
    [InlineData("bank.example", "https://evil.example/", true)]
    [InlineData("ngân-hàng.vn", "https://xn--ngn-hng-dwao.vn/", false)]
    [InlineData("ngân-hàng.vn", "https://ngân-hàng.vn/", false)]
    [InlineData("ngân-hàng.vn", "https://evil.example/", true)]
    public void A_link_text_that_names_a_file_or_the_same_host_is_not_deceptive(string text, string href, bool deceptive) =>
        SpamRules.Deceptive(text, href).Should().Be(deceptive);

    [Theory]
    [InlineData("You won't be charged a processing fee for this transfer.", false)]
    [InlineData("You won’t need your bank account details here.", false)]
    [InlineData("See what you wonder about: bank account details", false)]
    [InlineData("You won! Send us your bank account details.", true)]
    [InlineData("YOU HAVE WON the lottery", true)]
    [InlineData("Chúc mừng bạn trúng thưởng, chỉ cần trả phí xử lý.", true)]
    public void Prize_phrases_count_as_whole_words(string body, bool fraud) =>
        SpamRules.Score(Clean() with { TextBody = body }, null).Hits.Any(h => h.Code == "ADVANCE_FEE").Should().Be(fraud);

    [Fact]
    public void Mixed_script_domain_is_flagged()
    {
        SpamRules.MixedScripts("bluemаil.test").Should().BeTrue("Cyrillic а inside a Latin label");
        SpamRules.MixedScripts("ví-dụ.vn").Should().BeFalse("Vietnamese letters are Latin");
        SpamRules.MixedScripts("例子.广告").Should().BeFalse();
    }

    [Fact]
    public void Html_facts_and_block_list_names()
    {
        var (links, images) = SpamInputs.HtmlFacts("<p><a href=\"https://x.test/a\">Xem &amp; tải</a><img src=a><IMG src=b><a href='mailto:a@b'>m</a></p>");
        links.Should().Equal(("https://x.test/a", "Xem & tải"), ("mailto:a@b", "m"));
        images.Should().Be(2);
        DnsblChecker.ReverseName(IPAddress.Parse("192.0.2.99")).Should().Be("99.2.0.192");
        DnsblChecker.ReverseName(IPAddress.Parse("2001:db8::1")).Should().StartWith("1.0.0.0").And.EndWith("8.b.d.0.1.0.0.2");
        Greylisting.Network(IPAddress.Parse("203.0.113.77")).Should().Be("203.0.113.0/24");
    }
}

public class LookalikeTests
{
    [Theory]
    [InlineData("bluemaiI.test", true)]
    [InlineData("bluemaii-support.test", true)]
    [InlineData("secure-bluemail.com", true)]
    [InlineData("bluemail.test", false)]
    [InlineData("mx.bluemail.test", false)]
    [InlineData("blue.test", false)]
    [InlineData("doitac.test", false)]
    public void Imitations_of_our_domain(string domain, bool imitates) =>
        (SpamRules.LooksLike(domain, ["bluemail.test"]) is not null).Should().Be(imitates);
}

public class SpamRuleTranslationTests
{
    [Fact]
    public void Every_rule_code_the_scorer_emits_is_explained_in_the_web_ui()
    {
        var root = BlueMail.UnitTests.Conventions.Repo.Root;
        var source = File.ReadAllText(Path.Combine(root, "src", "BlueMail.Antispam", "SpamRules.cs"));
        var codes = System.Text.RegularExpressions.Regex.Matches(source, "\"([A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        codes.Should().Contain(["SPF_FAIL", "BAYES_999", "FROM_LOOKALIKE_DOMAIN"]);
        foreach (var lang in new[] { "en", "vi" })
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "web", "src", "i18n", "locales", lang + ".json")));
            var rules = doc.RootElement.GetProperty("spam").GetProperty("rule");
            codes.Where(c => !rules.TryGetProperty(c, out _)).Should().BeEmpty($"{lang}.json spam.rule needs every code");
        }
    }
}
