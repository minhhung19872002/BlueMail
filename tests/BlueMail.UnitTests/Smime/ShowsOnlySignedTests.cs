using System.Text;
using BlueMail.MailStore;
using BlueMail.Mime;

namespace BlueMail.UnitTests.SecureMail;

public sealed class ShowsOnlySignedTests
{
    private const string Part = "Content-Type: text/plain\r\n\r\nReal words.";

    private static bool Check(string body, string? covered)
    {
        var raw = Encoding.ASCII.GetBytes("Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; boundary=b\r\n\r\n" + body);
        return PgMailStore.ShowsOnlySigned(MimeMessage.Parse(raw).Root, raw, covered is null ? null : Encoding.ASCII.GetBytes(covered));
    }

    private static string Two(string first, string type = "application/pkcs7-signature") => $"--b\r\n{first}\r\n--b\r\nContent-Type: {type}\r\n\r\nAA==\r\n--b--\r\n";

    [Fact]
    public void Shown_content_must_be_the_bytes_the_signature_covers()
    {
        // BUG-425: the signature is checked by one parser and the message shown by another.
        Check(Two(Part), Part).Should().BeTrue();
        const string nested = "Content-Type: multipart/mixed; boundary=in\r\n\r\n--in\r\nContent-Type: text/plain\r\n\r\nx\r\n--in\r\n\r\ny\r\n--in--\r\n";
        Check(Two(nested), nested).Should().BeTrue();

        Check(Two(Part), null).Should().BeFalse("nothing was verified");
        Check(Two("Content-Type: text/plain\r\n\r\nOther words"), Part).Should().BeFalse("other bytes were verified");
        Check(Two(Part), Part[..^3]).Should().BeFalse("the part shown goes on after the verified bytes");
        Check(Two(Part, "text/html"), Part).Should().BeFalse("a signature part is not something to read");
        Check($"--b\r\n{Part}\r\n--b\r\nContent-Type: application/pkcs7-signature\r\n\r\nAA==\r\n--b\r\nContent-Type: text/html\r\n\r\nx\r\n--b--\r\n", Part)
            .Should().BeFalse("a third part is not signed");
    }
}
