using BlueMail.Application.Features.Calendar;

namespace BlueMail.UnitTests.Calendar;

/// <summary>Outlook "Events from email": schema.org bookings as airlines, hotels and restaurants send them.</summary>
public class ReservationTests
{
    private static readonly TimeZoneInfo Hcm = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");

    private static string Page(params string[] blocks) =>
        "<html><body><p>Cảm ơn quý khách</p>" + string.Concat(blocks.Select(b => $"<script type=\"application/ld+json\">{b}</script>")) + "</body></html>";

    [Fact]
    public void A_flight_with_offsets_and_a_hotel_in_local_time()
    {
        const string flight = """
            {"@context":"http://schema.org","@type":"FlightReservation","reservationNumber":"ABC123","reservationStatus":"http://schema.org/ReservationConfirmed",
             "reservationFor":{"@type":"Flight","flightNumber":"213","airline":{"@type":"Airline","name":"Vietnam Airlines","iataCode":"VN"},
               "departureAirport":{"@type":"Airport","name":"Nội Bài","iataCode":"HAN"},"departureTime":"2027-03-02T08:30:00+07:00",
               "arrivalAirport":{"@type":"Airport","name":"Tân Sơn Nhất","iataCode":"SGN"},"arrivalTime":"2027-03-02T10:40:00+07:00"}}
            """;
        const string hotel = """
            {"@context":"http://schema.org","@type":"LodgingReservation","reservationNumber":"H-9",
             "reservationFor":{"@type":"LodgingBusiness","name":"Khách sạn Sông Hàn","address":{"@type":"PostalAddress","streetAddress":"1 Bạch Đằng","addressLocality":"Đà Nẵng"}},
             "checkinTime":"2027-03-02T14:00:00","checkoutTime":"2027-03-04T12:00:00"}
            """;
        var list = ReservationParser.Parse(Page(flight, hotel), Hcm);
        list.Should().HaveCount(2);

        var f = list[0];
        f.Kind.Should().Be("flight");
        f.Args["flight"].Should().Be("VN213");
        f.Args["from"].Should().Be("HAN");
        f.Args["to"].Should().Be("SGN");
        f.Location.Should().Be("Nội Bài");
        f.Start.Should().Be(new DateTimeOffset(2027, 3, 2, 1, 30, 0, TimeSpan.Zero));
        f.End.Should().Be(new DateTimeOffset(2027, 3, 2, 3, 40, 0, TimeSpan.Zero));
        f.Number.Should().Be("ABC123");

        var h = list[1];
        h.Kind.Should().Be("lodging");
        h.Location.Should().Be("1 Bạch Đằng, Đà Nẵng");
        h.Start.Should().Be(new DateTimeOffset(2027, 3, 2, 7, 0, 0, TimeSpan.Zero), "14:00 without an offset is 14:00 in the reader's zone (UTC+7)");
        h.End.Should().Be(new DateTimeOffset(2027, 3, 4, 5, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void A_nul_in_a_booking_is_dropped()
    {
        // PostgreSQL text cannot hold U+0000: it stopped every booking of the message (BUG-486).
        const string odd = """{"@type":"FoodEstablishmentReservation","startTime":"2027-05-01T19:00:00+07:00","reservationNumber":"R\u00001","reservationFor":{"name":"Bếp\u0000 Việt","address":"1\u0000 Lê Lợi"}}""";
        var r = ReservationParser.Parse(Page(odd), Hcm).Should().ContainSingle().Subject;
        (r.Args["name"], r.Number, r.Location).Should().Be(("Bếp Việt", "R1", "1 Lê Lợi"));
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00")] // an unset date of the sender's program, before year 1 in UTC+7
    [InlineData("9999-12-31T23:59:59")] // no room for the default length
    [InlineData("9999-12-31T23:59:59-07:00")]
    [InlineData("\\ud800")] // half a character
    public void A_broken_booking_does_not_take_the_others_with_it(string time)
    {
        var broken = "{\"@type\":\"FoodEstablishmentReservation\",\"startTime\":\"" + time + "\",\"reservationFor\":{\"name\":\"A\"}}";
        const string good = """{"@type":"FoodEstablishmentReservation","startTime":"2027-05-01T19:00:00+07:00","reservationFor":{"name":"Bếp Việt"}}""";
        ReservationParser.Parse(Page("[" + broken + "," + good + "]"), Hcm).Should().ContainSingle().Which.Args["name"].Should().Be("Bếp Việt");
        ReservationParser.Parse(Page(broken, good), Hcm).Should().ContainSingle();
    }

    [Fact]
    public void Graphs_arrays_cancellations_and_noise()
    {
        const string graph = """
            {"@context":"http://schema.org","@graph":[
              {"@type":"FoodEstablishmentReservation","startTime":"2027-05-01T19:00:00+07:00","reservationFor":{"@type":"Restaurant","name":"Bếp Việt"}},
              {"@type":"EventReservation","reservationStatus":"http://schema.org/ReservationCancelled","reservationFor":{"@type":"Event","name":"Hoà nhạc","startDate":"2027-05-02T20:00:00+07:00"}},
              {"@type":"Organization","name":"Not a booking"}]}
            """;
        var list = ReservationParser.Parse(Page(graph, "{ not json", "[]", """{"@type":"FlightReservation","reservationFor":{"flightNumber":"1"}}"""), Hcm);
        var food = list.Should().ContainSingle().Which;
        food.Kind.Should().Be("food");
        food.Args["name"].Should().Be("Bếp Việt");
        (food.End - food.Start).Should().Be(TimeSpan.FromHours(2), "no end time: a two-hour table");

        ReservationParser.Parse("<p>no markup</p>", Hcm).Should().BeEmpty();
        var many = Page(Enumerable.Range(0, 20).Select(i => $$$"""{"@type":"EventReservation","reservationFor":{"name":"E{{{i}}}","startDate":"2027-06-01T10:00:00Z"}}""").ToArray());
        ReservationParser.Parse(many, Hcm).Count.Should().BeLessThanOrEqualTo(ReservationParser.MaxBlocks);
    }
}
