using System.Text;
using BlueMail.Application.Features.Contacts;
using BlueMail.Application.Features.Mail;
using BlueMail.Application.Features.Me;

namespace BlueMail.UnitTests.Contacts;

public class VCardTests
{
    /// <summary>PostgreSQL text cannot hold U+0000: one in a file failed the whole import with a 500 (BUG-486).</summary>
    [Fact]
    public void A_nul_in_a_file_is_dropped()
    {
        var card = VCard.Read("BEGIN:VCARD\r\nVERSION:2.1\r\nFN;ENCODING=QUOTED-PRINTABLE:An=00 Le\r\nORG:A\u0000CME\r\nEND:VCARD\r\n").Should().ContainSingle().Subject;
        (card.DisplayName, card.Org).Should().Be(("An Le", "ACME"));
        ContactCsv.Read("Name,Email\r\nA\u0000n,an@x.test\r\n").Should().ContainSingle().Which.DisplayName.Should().Be("An");
    }

    [Theory]
    [InlineData("UTF-7")] // .NET refuses it with NotSupportedException, not ArgumentException (fuzz "contacts")
    [InlineData("no-such-charset")]
    public void A_quoted_printable_value_in_an_unknown_or_refused_charset_is_read_as_utf8(string charset)
    {
        var cards = VCard.Read($"BEGIN:VCARD\r\nVERSION:2.1\r\nN;CHARSET={charset};ENCODING=QUOTED-PRINTABLE:=C4=90=E1=BB=97;Lan;;;\r\nEMAIL:lan@x.vn\r\nEND:VCARD\r\n");
        cards.Should().ContainSingle().Which.DisplayName.Should().Contain("Đỗ");
    }

    [Fact]
    public void A_lone_carriage_return_in_a_value_cannot_start_a_line_of_the_export()
    {
        // BUG-173: Escape turned CRLF and LF into \n but left a lone CR, which some readers end a line at.
        var written = VCard.Write([new ContactCard { DisplayName = "An\rEMAIL:evil@x.test", Notes = "a\rb", Title = "t\r" }]);
        written.Replace("\r\n", "\n", StringComparison.Ordinal).Should().NotContain("\r");
    }

    [Fact]
    public void Reads_vcard_4_3_and_2_1_with_folding_escapes_types_and_quoted_printable()
    {
        var text = "BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Nguyễn Văn An\r\nEMAIL;TYPE=work:an@acme.vn\r\nEMAIL;TYPE=home,pref:an.nguyen@\r\n gmail.com\r\n" +
                   "TEL;VALUE=uri;TYPE=cell:tel:+84-912-345-678\r\nORG:Công ty ACME\\, Hà Nội;Kinh doanh\r\nTITLE:Trưởng phòng\r\nNOTE:Dòng 1\\nDòng 2\r\nEND:VCARD\r\n" +
                   "BEGIN:VCARD\r\nVERSION:3.0\r\nN:Kowalska;Anna;;;\r\nitem1.EMAIL;type=INTERNET:anna@firma.pl\r\nEND:VCARD\r\n" +
                   "BEGIN:VCARD\r\nVERSION:2.1\r\nN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:=C4=90=E1=BB=97;H=C3=B9ng;;;\r\nEMAIL;INTERNET:hung@x.vn\r\nEND:VCARD\r\n";
        var cards = VCard.Read(text);
        cards.Should().HaveCount(3);
        cards[0].DisplayName.Should().Be("Nguyễn Văn An");
        cards[0].Emails.Should().Equal(new LabeledValue("an@acme.vn", "work"), new LabeledValue("an.nguyen@gmail.com", "home"));
        cards[0].Phones.Should().Equal(new LabeledValue("+84-912-345-678", "cell"));
        cards[0].Org.Should().Be("Công ty ACME, Hà Nội");
        cards[0].Notes.Should().Be("Dòng 1\nDòng 2");
        cards[1].DisplayName.Should().Be("Anna Kowalska");
        cards[1].Emails.Single().Value.Should().Be("anna@firma.pl");
        cards[2].DisplayName.Should().Be("Hùng Đỗ");
    }

    [Fact]
    public void Write_then_read_round_trips_and_folds_at_75_octets_without_splitting_characters()
    {
        var card = new ContactCard
        {
            DisplayName = "田中 健二, Kenji; \\ " + new string('ễ', 60),
            Emails = [new LabeledValue("kenji@example.jp", "work")],
            Phones = [new LabeledValue("+81 90 1234 5678", "cell")],
            Org = "株式会社",
            Notes = "a\nb",
            Photo = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3],
            PhotoType = "image/jpeg",
        };
        var text = VCard.Write([card]);
        foreach (var line in text.Split("\r\n"))
        {
            Encoding.UTF8.GetByteCount(line).Should().BeLessThanOrEqualTo(75);
        }

        var back = VCard.Read(text).Single();
        back.DisplayName.Should().Be(card.DisplayName);
        back.Emails.Should().Equal(card.Emails);
        back.Phones.Single().Value.Should().Be("+81901234 5678".Replace(" ", "", StringComparison.Ordinal));
        back.Org.Should().Be("株式会社");
        back.Notes.Should().Be("a\nb");
        back.Photo.Should().Equal(card.Photo);
    }

    [Fact]
    public void Photos_that_are_not_jpeg_or_png_or_too_big_are_dropped()
    {
        var big = Convert.ToBase64String(new byte[VCard.MaxPhotoBytes + 1]);
        VCard.Read($"BEGIN:VCARD\r\nFN:x\r\nPHOTO:data:image/jpeg;base64,{big}\r\nEND:VCARD\r\n").Single().Photo.Should().BeNull();
        VCard.Read("BEGIN:VCARD\r\nFN:x\r\nPHOTO:data:image/svg+xml;base64,PHN2Zy8+\r\nEND:VCARD\r\n").Single().Photo.Should().BeNull();
    }
}

public class ContactCsvTests
{
    /// <summary>BUG-754: Excel parts columns with ";" where the comma is the decimal sign, and with tabs in "Unicode text".</summary>
    [Theory]
    [InlineData("Name;E-mail Address;Notes\r\nLan;lan@x.test;\"a, b; c\"\r\n", "a, b; c")]
    [InlineData("Name\tE-mail Address\tNotes\r\nLan\tlan@x.test\ta, b; c\r\n", "a, b; c")]
    [InlineData("sep=;\r\nName;E-mail Address;Notes\r\nLan;lan@x.test;x\r\n", "x")]
    [InlineData("Name,\"E-mail Address\",Notes\r\nLan,lan@x.test,a; b; c; d\r\n", "a; b; c; d")]
    public void Columns_are_parted_by_what_the_first_line_uses(string csv, string notes)
    {
        var c = ContactCsv.Read(csv).Should().ContainSingle().Which;
        c.DisplayName.Should().Be("Lan");
        c.Emails.Should().ContainSingle().Which.Value.Should().Be("lan@x.test");
        c.Notes.Should().Be(notes);
    }

    /// <summary>BUG-754: Outlook and Excel's plain "CSV" write the code page of the person's Windows.</summary>
    [Fact]
    public void A_file_is_read_in_the_code_page_of_the_persons_windows()
    {
        const string text = "Name,Notes\r\nNguyễn Đặng Ước,Hà Nội\r\n";
        static string Read(byte[] b, string culture) => BlueMail.Application.Common.UploadedText.Decode(b, System.Globalization.CultureInfo.GetCultureInfo(culture));
        // windows-1258 has the vowels and the tones apart: "ễ" is ê and a combining tilde.
        var vietnamese = BlueMail.Mime.Charsets.GetEncoding("windows-1258")!;
        var apart = text.Replace("ễ", "ê\u0303").Replace("ặ", "ă\u0323").Replace("Ướ", "Ươ\u0301").Replace("ộ", "ô\u0323");
        Read(vietnamese.GetBytes(apart), "vi").Should().Be(text);
        Read(BlueMail.Mime.Charsets.GetEncoding("windows-1252")!.GetBytes("José Müller"), "en").Should().Be("José Müller");
        Read(BlueMail.Mime.Charsets.GetEncoding("shift_jis")!.GetBytes("山田 太郎"), "ja").Should().Be("山田 太郎");
        Read(Encoding.UTF8.GetBytes(text), "vi").Should().Be(text);
        Read([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)], "vi").Should().Be(text);
        Read([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)], "vi").Should().Be(text);
        Read([.. Encoding.UTF8.GetBytes(text), 0xE9], "vi").Should().Be(text + "\uFFFD", "one broken byte does not change how the rest is read");
        Read([], "vi").Should().BeEmpty();
    }

    [Fact]
    public void Google_and_outlook_exports_are_read()
    {
        var google = "﻿Name,Given Name,Family Name,E-mail 1 - Type,E-mail 1 - Value,Phone 1 - Type,Phone 1 - Value,Organization 1 - Name,Notes\r\n" +
                     "Trần Thị Lan,Lan,Trần,* Work,lan@acme.vn ::: lan.tran@gmail.com,Mobile,0912 345 678,ACME,\"Ghi chú, có dấu phẩy\r\nvà xuống dòng\"\r\n";
        var g = ContactCsv.Read(google).Single();
        g.DisplayName.Should().Be("Trần Thị Lan");
        g.Emails.Select(e => e.Value).Should().Equal("lan@acme.vn", "lan.tran@gmail.com");
        g.Emails[0].Label.Should().Be("work");
        g.Phones.Single().Value.Should().Be("0912 345 678");
        g.Org.Should().Be("ACME");
        g.Notes.Should().Be("Ghi chú, có dấu phẩy\r\nvà xuống dòng");

        var outlook = "First Name,Middle Name,Last Name,Company,Job Title,E-mail Address,Mobile Phone,Business Phone\r\nJohn,,Smith,Contoso,CEO,john@contoso.com,+1 555 0100,\r\n";
        var o = ContactCsv.Read(outlook).Single();
        o.DisplayName.Should().Be("John Smith");
        o.Title.Should().Be("CEO");
        o.Phones.Single().Label.Should().Be("mobile");
    }

    [Fact]
    public void Groups_come_from_google_labels_and_outlook_categories_and_go_back_as_labels()
    {
        var google = "Name,E-mail 1 - Value,Labels\r\nAn,an@x.test,* myContacts ::: Bạn bè ::: Công ty\r\n";
        ContactCsv.Read(google).Single().Categories.Should().Equal("Bạn bè", "Công ty");
        var oldGoogle = "Name,E-mail 1 - Value,Group Membership\r\nAn,an@x.test,* starred ::: Đội A\r\n";
        ContactCsv.Read(oldGoogle).Single().Categories.Should().Equal("Đội A");
        var outlook = "First Name,Last Name,E-mail Address,Categories\r\nJohn,Smith,john@contoso.com,Clients;VIP\r\n";
        ContactCsv.Read(outlook).Single().Categories.Should().Equal("Clients", "VIP");

        var written = ContactCsv.Write([new ContactCard { DisplayName = "An", Emails = [new LabeledValue("an@x.test", null)], Categories = ["Bạn bè", "Công ty"] }]);
        ContactCsv.Read(written).Single().Categories.Should().Equal("Bạn bè", "Công ty");
        ContactCsv.Read(written).Single().Favorite.Should().BeFalse();

        // Google's "starred" is a favourite, both ways.
        ContactCsv.Read(oldGoogle).Single().Favorite.Should().BeTrue();
        var star = ContactCsv.Write([new ContactCard { DisplayName = "B", Emails = [new LabeledValue("b@x.test", null)], Favorite = true }]);
        star.Should().Contain("starred");
        ContactCsv.Read(star).Single().Should().Match<ContactCard>(c => c.Favorite && c.Categories.Count == 0);
        var vcf = VCard.Write([new ContactCard { DisplayName = "B", Favorite = true, Categories = ["Đội A"] }]);
        VCard.Read(vcf).Single().Should().Match<ContactCard>(c => c.Favorite && c.Categories.SequenceEqual(new[] { "Đội A" }));
    }

    [Theory]
    [InlineData("\t=1+1")]
    [InlineData("\r=1+1")]
    [InlineData("+1+cmd|' /C calc'!A0")] // a digit after + or - kept a formula alive (BUG-207)
    [InlineData("-2+3+HYPERLINK(\"http://evil\")")]
    public void Export_neutralises_a_formula_behind_a_leading_tab_or_carriage_return(string name)
    {
        ContactCsv.Write([new ContactCard { DisplayName = name, Emails = [new LabeledValue("a@b.vn", "work")] }]).Should().Contain("'" + name.Replace("\"", "\"\"", StringComparison.Ordinal));
        BlueMail.Application.Features.Compliance.ExportBuilder.Csv(name).Should().Be("\"'" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"");
    }

    [Fact]
    public void Export_round_trips_and_neutralises_spreadsheet_formulas_but_not_phone_numbers()
    {
        var csv = ContactCsv.Write([new ContactCard
        {
            DisplayName = "=HYPERLINK(\"http://evil\")", Emails = [new LabeledValue("a@b.vn", "work")], Phones = [new LabeledValue("+84 912", "mobile")], Notes = "x, \"y\"",
        }]);
        csv.Should().Contain("'=HYPERLINK").And.Contain(",+84 912,");
        ContactCsv.Write([new ContactCard { DisplayName = "P", Phones = [new LabeledValue("+84 (24) 3825-1234", "work")] }]).Should().Contain(",+84 (24) 3825-1234,");
        var back = ContactCsv.Read(csv).Single();
        back.Emails.Single().Value.Should().Be("a@b.vn");
        back.Notes.Should().Be("x, \"y\"");
    }

    [Fact]
    public void Export_to_csv_keeps_every_address_and_number()
    {
        // BUG-703: three addresses, two numbers and one postal address were written; the rest was left out without a word.
        static List<LabeledValue> Many(int n, Func<int, string> value) => Enumerable.Range(1, n).Select(i => new LabeledValue(value(i), i % 2 == 0 ? "home" : "work")).ToList();
        var card = new ContactCard
        {
            DisplayName = "An", Emails = Many(8, i => $"an{i}@abc.vn"), Phones = Many(7, i => "+84 91200000" + i), Addresses = Many(6, i => i + " Tràng Tiền, Hà Nội"),
        };
        var back = ContactCsv.Read(ContactCsv.Write([card])).Single();
        back.Emails.Select(x => x.Value).Should().Equal(card.Emails.Select(x => x.Value));
        back.Phones.Select(x => x.Value).Should().Equal(card.Phones.Select(x => x.Value));
        back.Addresses.Select(x => x.Value).Should().Equal(card.Addresses.Select(x => x.Value));
        back.Emails.Take(5).Should().Equal(card.Emails.Take(5));
    }

    [Fact]
    public void Outlook_files_keep_their_addresses_and_second_numbers()
    {
        // BUG-704
        var c = ContactCsv.Read("First Name,Business Phone,Business Phone 2,Home Phone 2,Other Phone,Business Street,Business City,Business Postal Code,Business Country/Region,Home City\r\n"
                                + "An,024 1,024 2,024 3,024 4,1 Tràng Tiền,Hà Nội,100000,Việt Nam,Huế\r\n").Single();
        c.Phones.Select(p => (p.Value, p.Label)).Should().Equal(("024 1", "work"), ("024 2", "work"), ("024 3", "home"), ("024 4", null));
        c.Addresses.Should().Equal(new LabeledValue("1 Tràng Tiền, Hà Nội, 100000, Việt Nam", "work"), new LabeledValue("Huế", "home"));
        // Google's newer files name the kind "Label".
        ContactCsv.Read("First Name,Phone 1 - Label,Phone 1 - Value\r\nAn,Mobile,0912\r\n").Single().Phones.Should().Equal(new LabeledValue("0912", "mobile"));
    }

    [Fact]
    public void A_company_or_a_number_without_a_name_is_a_contact()
    {
        // BUG-702
        var read = ContactCsv.Read("Name,E-mail 1 - Value,Phone 1 - Value,Organization Name,Notes\r\n,,0900 1,ACME\r\n,,0900 2,\r\n,,,,only a note\r\n");
        read.Select(c => c.DisplayName).Should().Equal("ACME", "0900 2");
        var row = new BlueMail.Domain.Contacts.Contact();
        ContactMapping.Apply(row, VCard.Read("BEGIN:VCARD\r\nFN:\r\nTEL:0900 3\r\nEND:VCARD\r\n").Single());
        row.DisplayName.Should().Be("0900 3");
    }

    [Fact]
    public void Merge_unions_addresses_and_keeps_existing_fields()
    {
        var a = new ContactCard { DisplayName = "an@acme.vn", Emails = [new LabeledValue("an@acme.vn", null)], Phones = [new LabeledValue("0912 345 678", null)] };
        var b = new ContactCard { DisplayName = "Nguyễn An", Emails = [new LabeledValue("AN@acme.vn", "work"), new LabeledValue("an@gmail.com", null)],
            Phones = [new LabeledValue("0912-345-678", "mobile")], Org = "ACME" };
        var m = ContactMerge.Combine(a, b);
        m.DisplayName.Should().Be("Nguyễn An", "an address used as name is replaced by a real name");
        m.Emails.Should().HaveCount(2);
        m.Phones.Should().ContainSingle("same digits");
        m.Org.Should().Be("ACME");
    }

    [Fact]
    public void Merge_keeps_numbers_that_differ_only_in_letters()
    {
        static ContactCard Card(params string[] phones) => new() { DisplayName = "An", Phones = phones.Select(p => new LabeledValue(p, null)).ToList() };
        ContactMerge.Combine(Card("1800-FLOWERS", "reception"), Card("1800-TAXI", "front desk", "1800 flowers")).Phones.Select(p => p.Value)
            .Should().Equal("1800-FLOWERS", "reception", "1800-TAXI", "front desk");
    }

    [Fact]
    public void A_quoted_printable_line_goes_on_with_its_space_in_vcard_2_1()
    {
        // The space was taken for a folded line, which left the "=" in the text.
        var card = VCard.Read("BEGIN:VCARD\r\nVERSION:2.1\r\nFN:An\r\nNOTE;ENCODING=QUOTED-PRINTABLE:one=\r\n two=\r\nthree\r\nORG:AC\r\n ME\r\nEND:VCARD\r\n").Single();
        card.Notes.Should().Be("one twothree");
        card.Org.Should().Be("ACME");
    }
}

public class UnsubscribeAndSettingsTests
{
    [Fact]
    public void List_unsubscribe_header_is_understood()
    {
        var o = UnsubscribeOptions.Parse("<mailto:leave@news.vn?subject=unsubscribe>, <https://news.vn/u/123>", "List-Unsubscribe=One-Click");
        o.Https.Should().Be("https://news.vn/u/123");
        o.Mailto.Should().StartWith("mailto:leave@news.vn");
        o.OneClick.Should().BeTrue();
        UnsubscribeOptions.Parse("<http://news.vn/u>", null).Should().Match<UnsubscribeOptions>(x => !x.Any, "plain http is not offered");
        UnsubscribeOptions.Parse("<https://news.vn/u>", null).OneClick.Should().BeFalse("no List-Unsubscribe-Post");
    }

    [Fact]
    public void A_plus_in_an_unsubscribe_address_is_a_plus_rfc_6068()
    {
        var (to, query) = UnsubscribeHandler.ParseMailto("mailto:u+1@list.example?subject=unsub-ab+cd%20%2B1&body=a+b");
        to.Should().Be("u+1@list.example");
        query["subject"].Should().Be("unsub-ab+cd +1");
        query["body"].Should().Be("a+b");
    }

    [Fact]
    public void Settings_are_normalised_never_stored_invalid()
    {
        var s = MailSettings.Normalize(new MailSettings { PageSize = 7, UndoSendSeconds = 99, InboxCategories = ["SOCIAL", "NOPE"], Theme = "PINK" });
        s.PageSize.Should().Be(50);
        s.UndoSendSeconds.Should().Be(10);
        s.InboxCategories.Should().Equal("PRIMARY", "SOCIAL");
        s.Theme.Should().Be("SYSTEM");
        MailSettings.Normalize(new MailSettings { TextSize = "HUGE" }).TextSize.Should().Be("MEDIUM");
        MailSettings.Normalize(new MailSettings { TextSize = "XLARGE" }).TextSize.Should().Be("XLARGE");
        MailSettings.Normalize(new MailSettings { CalendarTimeScale = 7 }).CalendarTimeScale.Should().Be(30);
        MailSettings.Normalize(new MailSettings { CalendarTimeScale = 15 }).CalendarTimeScale.Should().Be(15);
        MailSettings.Normalize(new MailSettings { ComposeFontFamily = "COMIC", ComposeFontSize = "TINY" })
            .Should().Match<MailSettings>(x => x.ComposeFontFamily == "DEFAULT" && x.ComposeFontSize == "DEFAULT");
        MailSettings.Normalize(new MailSettings { ComposeFontFamily = "MONO", ComposeFontSize = "HUGE" })
            .Should().Match<MailSettings>(x => x.ComposeFontFamily == "MONO" && x.ComposeFontSize == "HUGE");
        MailSettings.Parse("{not json").Should().BeEquivalentTo(new MailSettings());
    }

    [Fact]
    public void Favorites_and_quick_steps_are_normalised()
    {
        var label = Guid.NewGuid();
        var s = MailSettings.Normalize(new MailSettings
        {
            Favorites = ["/mail/inbox", "/mail/inbox", "https://evil.example", "/mail/", "/mail/label/" + label],
            QuickSteps =
            [
                new QuickStep("a", "  Đã xử lý  ", [new("markRead", null), new("addLabel", label), new("archive", null), new("deleteForever", null), new("moveTo", null)]),
                new QuickStep("b", "Only bad", [new("reportPhishing", null), new("spam", null)]),
                new QuickStep("", new string('x', 60), [new("star", null)]),
                new QuickStep("a", "Duplicate id", [new("star", null)]),
            ],
        });
        s.Favorites.Should().Equal("/mail/inbox", "/mail/label/" + label);
        s.QuickSteps.Should().HaveCount(2, "a step with no allowed action and a duplicate id are dropped");
        s.QuickSteps[0].Name.Should().Be("Đã xử lý");
        s.QuickSteps[0].Actions.Select(a => a.Action).Should().Equal("markRead", "addLabel", "archive");
        s.QuickSteps[1].Name.Should().HaveLength(40);
        s.QuickSteps[1].Id.Should().NotBeEmpty();
    }

    [Fact]
    public void Calendar_conditional_formatting_rules_are_normalised()
    {
        var s = MailSettings.Normalize(new MailSettings
        {
            CalendarFormatting =
            [
                new CalendarFormatRule("a", "  Khách hàng  ", "subject", "  khách hàng ", "red"),
                new CalendarFormatRule("b", "", "ORGANIZER", "giamdoc@", "purple", Enabled: false),
                new CalendarFormatRule("c", "Bad field", "BODY", "x", "red"),
                new CalendarFormatRule("d", "Bad colour", "SUBJECT", "x", "pink"),
                new CalendarFormatRule("e", "No text", "LOCATION", "   ", "green"),
                new CalendarFormatRule("a", "Duplicate id", "LOCATION", "Phòng 3", "teal"),
                new CalendarFormatRule("", new string('n', 60), "LOCATION", new string('p', 150), "teal"),
            ],
        });
        s.CalendarFormatting.Select(r => (r.Id, r.Name, r.Field, r.Contains, r.Color, r.Enabled)).Take(2).Should().Equal(
            ("a", "Khách hàng", "SUBJECT", "khách hàng", "red", true), ("b", "giamdoc@", "ORGANIZER", "giamdoc@", "purple", false));
        s.CalendarFormatting.Should().HaveCount(3);
        var last = s.CalendarFormatting[2];
        last.Id.Should().NotBeEmpty();
        last.Name.Should().HaveLength(40);
        last.Contains.Should().HaveLength(100);
        MailSettings.Normalize(new MailSettings { CalendarFormatting = Enumerable.Range(0, 30)
            .Select(i => new CalendarFormatRule("r" + i, "R", "SUBJECT", "x", "blue")).ToList() }).CalendarFormatting.Should().HaveCount(MailSettings.MaxCalendarFormatRules);
    }

    [Fact]
    public void Calendar_groups_are_normalised()
    {
        var a = Guid.NewGuid();
        var s = MailSettings.Normalize(new MailSettings
        {
            CalendarGroups =
            [
                new CalendarGroup("g1", "  Team  ", [a, a, Guid.Empty]),
                new CalendarGroup("g2", "Empty", [Guid.Empty]),
                new CalendarGroup("g1", "Duplicate", [a]),
                new CalendarGroup("", " ", [a]),
            ],
        });
        s.CalendarGroups.Should().ContainSingle();
        s.CalendarGroups[0].Should().BeEquivalentTo(new CalendarGroup("g1", "Team", [a]));
    }

    [Fact]
    public void Mark_as_read_choices_are_kept_within_bounds()
    {
        MailSettings.Normalize(new MailSettings { MarkAsRead = "DELAY", MarkAsReadSeconds = 500 }).Should().Match<MailSettings>(x => x.MarkAsRead == "DELAY" && x.MarkAsReadSeconds == 60);
        MailSettings.Normalize(new MailSettings { MarkAsRead = "SOMETIMES", MarkAsReadSeconds = 0 }).Should().Match<MailSettings>(x => x.MarkAsRead == "IMMEDIATE" && x.MarkAsReadSeconds == 1);
        MailSettings.Normalize(new MailSettings { MarkAsRead = "ON_LEAVE" }).MarkAsRead.Should().Be("ON_LEAVE");
        MailSettings.Normalize(new MailSettings { ConversationOrder = "NEWEST_FIRST" }).ConversationOrder.Should().Be("NEWEST_FIRST");
        MailSettings.Normalize(new MailSettings { ConversationOrder = "RANDOM" }).ConversationOrder.Should().Be("OLDEST_FIRST");
        MailSettings.Normalize(new MailSettings { BlockedTopLevelDomains = [".RU", "cn", "cn", "x", "1ab", "b@d", " xn--p1ai "] }).BlockedTopLevelDomains
            .Should().Equal("ru", "cn", "xn--p1ai");
        MailSettings.Normalize(new MailSettings { SafeRecipients = ["Dev@Lists.VN", "@lists.vn", "lists.vn", "not an address", ""] }).SafeRecipients
            .Should().Equal("dev@lists.vn", "lists.vn");
        MailSettings.Normalize(new MailSettings { DefaultReminderMinutes = 99_999 }).DefaultReminderMinutes.Should().Be(10);
        MailSettings.Normalize(new MailSettings { AutoArchiveDays = 0 }).AutoArchiveDays.Should().BeNull();
        MailSettings.Normalize(new MailSettings { ComposeFormat = "RTF" }).ComposeFormat.Should().Be("HTML");
        MailSettings.Normalize(new MailSettings { AutoArchiveDays = 90 }).AutoArchiveDays.Should().Be(90);
        MailSettings.Normalize(new MailSettings { DefaultReminderMinutes = null }).DefaultReminderMinutes.Should().BeNull("no reminder is a choice");
        MailSettings.Normalize(new MailSettings { BlockedEncodings = ["CYRILLIC", "KLINGON", "CYRILLIC", "KOREAN"] }).BlockedEncodings.Should().Equal("CYRILLIC", "KOREAN");
        BlockedEncodings.Matches(["UTF-8", "\"KOI8-R\""], ["CYRILLIC"]).Should().BeTrue();
        BlockedEncodings.Matches(["utf-8", "iso-8859-1", null], ["CYRILLIC", "JAPANESE"]).Should().BeFalse();
        BlockedEncodings.Matches(["koi8-r"], []).Should().BeFalse();
        var cal = MailSettings.Normalize(new MailSettings { WorkDays = [5, 1, 1, 9], WorkStartHour = 9, WorkEndHour = 18, SecondTimeZone = "Europe/Paris" });
        cal.WorkDays.Should().Equal(1, 5);
        (cal.WorkStartHour, cal.WorkEndHour, cal.SecondTimeZone).Should().Be((9, 18, "Europe/Paris"));
        var bad = MailSettings.Normalize(new MailSettings { WorkDays = [], WorkStartHour = 18, WorkEndHour = 9, SecondTimeZone = "Mars/Base" });
        bad.WorkDays.Should().Equal(1, 2, 3, 4, 5);
        (bad.WorkStartHour, bad.WorkEndHour, bad.SecondTimeZone).Should().Be((8, 17, (string?)null));
    }

    [Fact]
    public void Search_folders_keep_only_queries_that_parse()
    {
        var s = MailSettings.Normalize(new MailSettings
        {
            SearchFolders =
            [
                new SearchFolder("f1", "  Unread  ", " is:unread "),
                new SearchFolder("f2", "Broken", "is:nothing"),
                new SearchFolder("f3", "Empty", "  "),
                new SearchFolder("f1", "Duplicate", "is:starred"),
                new SearchFolder("", "Big mail with a very long name that goes past forty characters", "larger:5M has:attachment"),
            ],
        });
        s.SearchFolders.Should().HaveCount(2);
        s.SearchFolders[0].Should().BeEquivalentTo(new SearchFolder("f1", "Unread", "is:unread"));
        s.SearchFolders[1].Name.Should().HaveLength(40);
        s.SearchFolders[1].Id.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("{is:unread is:starred}")]
    [InlineData("{from:an@a.test to:an@a.test}")]
    [InlineData("{\"hợp đồng\" \"báo giá\"}")]
    [InlineData("has:userlabels")]
    [InlineData("older_than:1y")]
    [InlineData("larger:1M")]
    public void The_web_search_folder_presets_are_valid_queries(string query) =>
        MailSettings.Normalize(new MailSettings { SearchFolders = [new SearchFolder("f", "F", query)] }).SearchFolders.Should().ContainSingle();
}

public class ContactDetailsTests
{
    [Theory]
    [InlineData("19850412", "1985-04-12")]
    [InlineData("1985-04-12", "1985-04-12")]
    [InlineData("1985-04-12T00:00:00Z", "1985-04-12")]
    [InlineData("19850412T000000", "1985-04-12")]
    [InlineData("19850412T000000Z", "1985-04-12")]
    [InlineData("--0412", "--04-12")]
    [InlineData("--02-29", "--02-29")]
    [InlineData("1985-02-30", null)]
    [InlineData("tomorrow", null)]
    [InlineData("", null)]
    public void Birthdays_are_normalised(string input, string? expected) => Birthdays.Normalize(input).Should().Be(expected);

    [Fact]
    public void A_29_february_birthday_falls_on_the_28th_in_other_years()
    {
        Birthdays.In("--02-29", 2027).Should().Be(new DateOnly(2027, 2, 28));
        Birthdays.In("2000-02-29", 2028).Should().Be(new DateOnly(2028, 2, 29));
        Birthdays.In(null, 2027).Should().BeNull();
    }

    [Fact]
    public void Outlook_details_round_trip_through_vcard()
    {
        var card = new ContactCard
        {
            DisplayName = "Trần Văn An", Org = "Công ty ABC", Department = "Kế toán; thuế", Website = "https://abc.vn/an",
            Addresses = [new LabeledValue("12 Lê Lợi, Quận 1, TP HCM", "work")], Birthday = "--04-12",
        };
        var text = VCard.Write([card]);
        text.Should().Contain("ORG:Công ty ABC;Kế toán\\; thuế").And.Contain("BDAY:--0412").And.Contain("URL:https://abc.vn/an").And.Contain("ADR;TYPE=work:;;12 Lê Lợi\\, Quận 1\\, TP HCM;;;;");
        var back = VCard.Read(text).Single();
        back.Department.Should().Be("Kế toán; thuế");
        back.Birthday.Should().Be("--04-12");
        back.Website.Should().Be("https://abc.vn/an");
        back.Addresses.Should().ContainSingle().Which.Value.Should().Be("12 Lê Lợi, Quận 1, TP HCM");
    }

    [Fact]
    public void Structured_addresses_from_other_programs_become_one_line()
    {
        var text = "BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Bob\r\nADR;TYPE=HOME:;;1 Main St;Springfield;IL;62701;USA\r\nBDAY:1990-07-04\r\nEND:VCARD\r\n";
        var c = VCard.Read(text).Single();
        c.Addresses.Single().Value.Should().Be("1 Main St, Springfield, IL, 62701, USA");
        c.Addresses.Single().Label.Should().Be("home");
        c.Birthday.Should().Be("1990-07-04");
    }

    [Fact]
    public void Outlook_csv_columns_are_read()
    {
        var csv = "First Name,Last Name,E-mail Address,Department,Web Page,Birthday,Business Address\r\nAn,Tran,an@abc.vn,Sales,abc.vn,1985-04-12,\"1 Le Loi, HCM\"\r\n";
        var c = ContactCsv.Read(csv).Single();
        c.Department.Should().Be("Sales");
        c.Website.Should().Be("abc.vn");
        c.Birthday.Should().Be("1985-04-12");
        c.Addresses.Single().Should().Be(new LabeledValue("1 Le Loi, HCM", "work"));
    }

    [Fact]
    public void Nickname_manager_and_anniversary_round_trip_through_vcard_and_csv()
    {
        var card = new ContactCard { DisplayName = "Trần Văn An", Nickname = "An béo", Manager = "Lê Thị Hoa, Trưởng phòng", Anniversary = "2015-10-20" };
        var text = VCard.Write([card]);
        text.Should().Contain("NICKNAME:An béo").And.Contain("X-MS-MANAGER:Lê Thị Hoa\\, Trưởng phòng").And.Contain("ANNIVERSARY:20151020");
        var back = VCard.Read(text).Single();
        (back.Nickname, back.Manager, back.Anniversary).Should().Be(("An béo", "Lê Thị Hoa, Trưởng phòng", "2015-10-20"));

        var csv = ContactCsv.Read(ContactCsv.Write([card])).Single();
        (csv.Nickname, csv.Manager, csv.Anniversary).Should().Be(("An béo", "Lê Thị Hoa, Trưởng phòng", "2015-10-20"));
        var outlook = ContactCsv.Read("First Name,E-mail Address,Nickname,Manager's Name,Anniversary\r\nAn,an@abc.vn,Bin,Mr Lâm,--10-20\r\n").Single();
        (outlook.Nickname, outlook.Manager, outlook.Anniversary).Should().Be(("Bin", "Mr Lâm", "--10-20"));
        VCard.Read("BEGIN:VCARD\r\nVERSION:3.0\r\nFN:X\r\nX-ANNIVERSARY:2001-02-03\r\nEND:VCARD\r\n").Single().Anniversary.Should().Be("2001-02-03");
    }

    [Fact]
    public void Categories_are_read_without_googles_system_groups_and_written_back_rfc_6350()
    {
        var cards = VCard.Read("BEGIN:VCARD\r\nVERSION:4.0\r\nFN:A\r\nCATEGORIES:myContacts,Friends,Work\\, Hanoi\r\nCATEGORIES: Friends ,starred,\r\nEND:VCARD\r\n");
        cards.Single().Categories.Should().Equal("Friends", "Work, Hanoi");
        var again = VCard.Read(VCard.Write(cards)).Single();
        again.Categories.Should().Equal("Friends", "Work, Hanoi");
        VCard.Write([new ContactCard { DisplayName = "B" }]).Should().NotContain("CATEGORIES");
        VCard.Categories(Enumerable.Range(0, 30).Select(i => "g" + i).Append(new string('x', 201))).Should().HaveCount(20);
    }

    [Fact]
    public async Task Csv_export_is_written_card_by_card()
    {
        // BUG-395: the CSV export built the whole file as one string (and two copies of its bytes) for up to 50 000 contacts.
        var output = new StringWriter();
        var writtenBeforeSecond = -1;
        async IAsyncEnumerable<ContactCard> Cards()
        {
            yield return new ContactCard { DisplayName = "First", Emails = [new LabeledValue("a@x.test", null)] };
            await Task.Yield();
            writtenBeforeSecond = output.ToString().Length;
            yield return new ContactCard { DisplayName = "Second", Emails = [new LabeledValue("b@x.test", null)] };
        }

        await ContactCsv.WriteAsync(output, Cards(), default);
        output.ToString().Should().Be(ContactCsv.Write([
            new ContactCard { DisplayName = "First", Emails = [new LabeledValue("a@x.test", null)] },
            new ContactCard { DisplayName = "Second", Emails = [new LabeledValue("b@x.test", null)] }]));
        output.ToString()[..writtenBeforeSecond].Should().Contain("First", "the first card is out before the second is read");
    }

    [Theory]
    [InlineData("example.com", "0901 234 567", true)]
    [InlineData("https://example.com/a?b=c", null, true)]
    [InlineData("", null, true)]
    [InlineData("my page", null, false)]
    [InlineData("ftp://example.com", null, false)]
    [InlineData("javascript://example.com", null, false)]
    [InlineData(null, "+84 901 234 567, then ask the front desk for extension 1234", false)]
    public void A_contact_with_a_field_that_cannot_be_kept_is_refused(string? site, string? phone, bool ok)
    {
        // BUG-690: the web page and the phone number were dropped, and the contact answered as saved.
        var c = new SaveContactCommand(null, "An", [], phone is null ? [] : [new LabeledValue(phone, null)], null, null, null, null, Website: site);
        new SaveContactValidator().Validate(c).IsValid.Should().Be(ok);
        (ContactMapping.WebAddress(site) is not null || string.IsNullOrEmpty(site)).Should().Be(ok || site is null);
    }
}
