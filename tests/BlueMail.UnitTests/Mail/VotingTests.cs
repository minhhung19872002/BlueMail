using System.Text;
using BlueMail.MailStore;
using BlueMail.Mime;

namespace BlueMail.UnitTests.Mail;

public class VotingTests
{
    private static MessageFacts Facts(string raw)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw));
        return MessageFacts.Extract(MimeMessage.Parse(stream), stream);
    }

    [Fact]
    public void Options_are_cleaned_and_bounded()
    {
        Voting.Normalize([" Approve ", "Reject", "approve", "", "a;b", "Hỏi: lại", new string('x', 60), "4", "5", "6"])
            .Should().Equal("Approve", "Reject", "ab", "Hỏi lại", new string('x', 40), "4");
        Voting.Normalize(["Only one"]).Should().BeNull("a vote needs a choice");
        Voting.Normalize(null).Should().BeNull();
        Voting.Format(["Có", "Không"]).Should().Be("Có;Không");
    }

    [Fact]
    public void The_header_is_read_back_including_encoded_words()
    {
        var plain = Facts("From: a@x.test\r\nTo: b@x.test\r\nSubject: Duyệt\r\nX-BlueMail-Voting: Approve;Reject\r\n\r\nBody\r\n");
        plain.VotingOptions.Should().Equal("Approve", "Reject");

        var encoded = EncodedWords.Encode("Đồng ý;Từ chối");
        Facts($"From: a@x.test\r\nSubject: x\r\nX-BlueMail-Voting: {encoded}\r\n\r\nBody\r\n").VotingOptions.Should().Equal("Đồng ý", "Từ chối");

        Facts("From: a@x.test\r\nSubject: x\r\n\r\nBody\r\n").VotingOptions.Should().BeNull();
    }
}
