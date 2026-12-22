using BlueMail.Application.Features.Calendar;
using BlueMail.Dns;

namespace BlueMail.UnitTests.Dns;

public class DnsRecordLengthTests
{
    [Theory]
    [InlineData(DnsType.A)]
    [InlineData(DnsType.AAAA)]
    [InlineData(DnsType.MX)]
    [InlineData(DnsType.SRV)]
    [InlineData(DnsType.TLSA)]
    [InlineData(DnsType.DS)]
    [InlineData(DnsType.DNSKEY)]
    [InlineData(DnsType.RRSIG)]
    [InlineData(DnsType.NSEC3)]
    public void A_record_too_short_for_its_type_makes_the_message_unusable(DnsType type)
    {
        // Header with one answer; the root as owner; type, class IN, TTL 60, two bytes of data.
        byte[] m = [0, 1, 0x81, 0x80, 0, 0, 0, 1, 0, 0, 0, 0, 0, (byte)((int)type >> 8), (byte)type, 0, 1, 0, 0, 0, 60, 0, 2, 0, 0];
        var decode = () => DnsWire.Decode(m);
        decode.Should().Throw<DnsFormatException>("whoever reads the record takes its data as that of its type");
    }

    [Fact]
    public void A_record_of_a_type_not_known_is_kept_as_it_is()
    {
        byte[] m = [0, 1, 0x81, 0x80, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0x04, 0xD2, 0, 1, 0, 0, 0, 60, 0, 2, 7, 8];
        DnsWire.Decode(m).Answers.Should().ContainSingle().Which.Data.Should().BeOfType<UnknownData>().Which.Raw.Should().Equal(7, 8);
    }

    [Fact]
    public void Lunar_dates_and_holidays_at_the_ends_of_the_calendar_do_not_throw()
    {
        var v = new LunarDatesValidator();
        v.Validate(new LunarDatesQuery(DateOnly.MinValue, DateOnly.MinValue.AddDays(5))).IsValid.Should().BeFalse();
        v.Validate(new LunarDatesQuery(DateOnly.MaxValue.AddDays(-5), DateOnly.MaxValue)).IsValid.Should().BeFalse();
        v.Validate(new LunarDatesQuery(new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 10))).IsValid.Should().BeTrue();
        foreach (var country in PublicHolidays.Countries)
        {
            PublicHolidays.In(country, 1).Should().BeEmpty();
            PublicHolidays.In(country, 9999).Should().BeEmpty();
            PublicHolidays.In(country, 2027).Should().NotBeEmpty();
        }
    }
}
