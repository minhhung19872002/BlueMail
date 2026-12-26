using BlueMail.Application.Features.Mail;
using BlueMail.Application.Features.Sending;

namespace BlueMail.UnitTests.Mail;

public class DriveSharingTests
{
    [Fact]
    public void A_link_with_an_ampersand_is_found_in_the_text()
    {
        // The HTML writes "&amp;": the link counted as deleted, and its recipients could not open the file.
        DraftDriveLink Link(string id, string url) => new(id, id + ".pdf", url, "view");
        const string html = "<p><a href=\"https://drive.example/f?id=1&amp;v=2\">a</a> <a href=\"https://drive.example/s/2\">b</a></p>";
        DriveSharing.Normalize([Link("a", "https://drive.example/f?id=1&v=2"), Link("b", "https://drive.example/s/2"), Link("gone", "https://drive.example/f?id=3&v=2")], html)
            .Select(l => l.Id).Should().Equal("a", "b");
    }
}
