using System.Text;
using BlueMail.Application.Features.Mail;

namespace BlueMail.UnitTests.Mail;

public class OriginalTextTests
{
    /// <summary>BUG-755: "Show original" of a long message cut inside a letter showed the whole of it as Latin-1.</summary>
    [Theory]
    [InlineData("Kính gửi ế")] // three bytes
    [InlineData("Kính gửi đ")] // two
    [InlineData("Kính gửi 😀")] // four
    public void A_cut_inside_a_character_leaves_that_one_out(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var whole = Encoding.UTF8.GetByteCount("Kính gửi ");
        GetOriginalHandler.Text(bytes, cut: true).Should().Be(text);
        for (var n = whole; n < bytes.Length; n++)
        {
            GetOriginalHandler.Text(bytes.AsSpan(0, n), cut: true).Should().Be("Kính gửi ", $"{n} bytes");
        }
    }

    [Fact]
    public void What_is_not_utf8_is_latin1()
    {
        GetOriginalHandler.Text([0xE9, 0x20, 0x41], cut: true).Should().Be("é A");
        GetOriginalHandler.Text([0xE9, 0x41, 0xE9], cut: true).Should().Be("éAé");
        GetOriginalHandler.Text([0x41, 0xE9], cut: false).Should().Be("Aé", "a whole message has no letter cut in two");
        GetOriginalHandler.Text([], cut: true).Should().BeEmpty();
    }
}
