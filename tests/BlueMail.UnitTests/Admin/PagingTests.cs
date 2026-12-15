using BlueMail.Application.Common;

namespace BlueMail.UnitTests.Admin;

/// <summary>Page numbers come from the query string: any int must give a valid offset.</summary>
public sealed class PagingTests
{
    [Theory]
    [InlineData(int.MaxValue, 50)]
    [InlineData(int.MaxValue, int.MaxValue)]
    [InlineData(50_000_000, 200)]
    [InlineData(int.MinValue, int.MinValue)]
    public void Any_page_gives_an_offset_that_does_not_overflow(int page, int pageSize)
    {
        // BUG-161: (page - 1) * size wrapped to a negative OFFSET, which PostgreSQL refuses (500 instead of an empty page).
        var (p, size) = Paging.Clamp(page, pageSize);
        var offset = checked((long)(p - 1) * size);
        offset.Should().BeInRange(0, int.MaxValue);
        size.Should().BeInRange(1, Paging.MaxPageSize);
        p.Should().BeGreaterThanOrEqualTo(1);
    }
}
