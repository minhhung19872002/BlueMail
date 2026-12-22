using BlueMail.Application.Features.Contacts;

namespace BlueMail.UnitTests.Security;

public class ContactCsvTimeTests
{
    [Fact]
    public void A_file_of_many_columns_and_rows_is_read_in_time()
    {
        // BUG-436: every cell looked through the whole first line.
        var text = new string(',', 200_000) + "Name\n" + string.Concat(Enumerable.Repeat("a\n", 20_000));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        ContactCsv.Read(text).Should().BeEmpty();
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void The_first_of_two_columns_of_one_name_counts() =>
        ContactCsv.Read("name,E-mail Address,NAME\nAn,an@x.test,Khác\n").Should().ContainSingle().Which.DisplayName.Should().Be("An");
}
