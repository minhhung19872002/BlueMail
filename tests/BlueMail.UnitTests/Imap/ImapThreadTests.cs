using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BlueMail.Imap;
using BlueMail.MailStore;
using BlueMail.Mime;
using FluentAssertions;

namespace BlueMail.UnitTests.Imap;

/// <summary>THREAD (RFC 5256): small cases here, and Dovecot imaptest's thread scripts when they are downloaded (docs/06 Phase 11).</summary>
public partial class ImapThreadTests
{
    private static ImapThread.Message M(int seq, string? id, string subject, int minute, string? inReplyTo = null, params string[] refs) =>
        new(seq, seq, id, inReplyTo, refs, subject, new DateTimeOffset(2026, 1, 1, 10, minute, 0, TimeSpan.Zero));

    [Fact]
    public void References_link_replies_under_their_parents_and_order_by_date()
    {
        var messages = new[]
        {
            M(1, "a@x", "plan", 0), M(2, "b@x", "Re: plan", 5, "a@x", "a@x"), M(3, "c@x", "other", 1),
            M(4, "d@x", "Re: plan", 6, null, "a@x", "b@x"), M(5, "e@x", "Re: plan", 7, "a@x"),
        };
        ImapThread.References(messages).Should().Be("(1 (2 4)(5))(3)");
    }

    [Fact]
    public void References_gather_threads_by_subject_and_a_missing_parent_becomes_a_dummy()
    {
        var messages = new[]
        {
            // 1 and 2 answer the same message, which is not in the folder: a dummy holds them at the root.
            M(1, "a@x", "Re: q", 0, null, "gone@x"), M(2, "b@x", "Re: q", 1, null, "gone@x"),
            // 3 and 4 are not linked but share the base subject; 4 is not a reply, so 3 goes under it.
            M(3, "c@x", "Re: lunch", 2), M(4, "d@x", "lunch", 3),
        };
        ImapThread.References(messages).Should().Be("((1)(2))(4 3)");
    }

    [Fact]
    public void Ordered_subject_puts_every_later_message_under_the_first()
    {
        var messages = new[] { M(1, null, "a", 3), M(2, null, "Re: a", 1), M(3, null, "b", 2), M(4, null, "A", 4) };
        ImapThread.OrderedSubject(messages).Should().Be("(2 (1)(4))(3)");
    }

    [Fact]
    public void Imaptest_thread_scripts_when_downloaded()
    {
        var dir = FindScripts();
        if (dir is null)
        {
            return; // the scripts are downloaded for the Phase 11 check only (git-ignored)
        }

        var checkedScripts = 0;
        var wrong = new List<string>();
        foreach (var script in Directory.GetFiles(dir, "thread*").Where(f => !f.EndsWith(".mbox", StringComparison.Ordinal)))
        {
            var lines = File.ReadAllLines(script);
            var command = lines.FirstOrDefault(l => l.StartsWith("ok thread ", StringComparison.OrdinalIgnoreCase));
            var at = Array.IndexOf(lines, command);
            if (command is null || !command.EndsWith(" us-ascii all", StringComparison.OrdinalIgnoreCase) || at + 1 >= lines.Length)
            {
                continue;
            }

            var expected = lines[at + 1].Trim();
            var algorithm = command.Split(' ')[2].ToUpperInvariant();
            var messages = Mbox(File.ReadAllBytes(script + ".mbox"));
            var appended = lines.Take(at).Count(l => l.Trim().Equals("ok append", StringComparison.OrdinalIgnoreCase));
            if (appended > 0)
            {
                messages = [.. messages.Take(appended)]; // "state: created" scripts append only the first messages
            }
            var got = "* thread " + (algorithm == "REFERENCES" ? ImapThread.References(messages) : ImapThread.OrderedSubject(messages));
            if (!string.Equals(got, expected, StringComparison.OrdinalIgnoreCase))
            {
                wrong.Add($"{Path.GetFileName(script)}: expected {expected}, got {got}");
            }

            checkedScripts++;
        }

        wrong.Should().BeEmpty();
        checkedScripts.Should().BeGreaterThan(5);
    }

    private static string? FindScripts()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "tests", "interop", "out", "imaptest", "imaptest-main", "src", "tests");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    [GeneratedRegex(@"^From \S+\s+(?<date>\w{3} \w{3} +\d+ \d\d:\d\d:\d\d \d{4})(?: (?<zone>[+-]\d{4}))?", RegexOptions.Multiline)]
    private static partial Regex FromLine();

    /// <summary>Messages of an mbox as the store keeps them (MessageFacts), with the "From " line as the arrival time.</summary>
    private static List<ImapThread.Message> Mbox(byte[] bytes)
    {
        var text = Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
        var starts = FromLine().Matches(text).ToList();
        var result = new List<ImapThread.Message>();
        for (var k = 0; k < starts.Count; k++)
        {
            var bodyStart = text.IndexOf('\n', starts[k].Index) + 1;
            var end = k + 1 < starts.Count ? starts[k + 1].Index : text.Length;
            var raw = Encoding.Latin1.GetBytes(text[bodyStart..end].Replace("\n", "\r\n", StringComparison.Ordinal));
            using var stream = new MemoryStream(raw);
            var facts = MessageFacts.Extract(MimeMessage.Parse(stream), stream);
            var zone = starts[k].Groups["zone"].Success ? starts[k].Groups["zone"].Value : "+0000";
            var arrival = DateTimeOffset.ParseExact(Regex.Replace(starts[k].Groups["date"].Value, " +", " ") + " " + zone[..3] + ":" + zone[3..],
                "ddd MMM d HH:mm:ss yyyy zzz", CultureInfo.InvariantCulture);
            result.Add(new ImapThread.Message(k + 1, k + 1, facts.RfcMessageId, facts.InReplyTo, facts.References, facts.Subject ?? "", facts.Date ?? arrival));
        }

        return result;
    }
}
