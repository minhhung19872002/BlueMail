"""Sends a flight confirmation with schema.org JSON-LD from doitac.test (through its DKIM-signing Postfix, so DMARC passes).

Usage (in the tools container): python /work/tests/interop/send_booking.py <recipient> <tag>
Used by the e2e spec of Outlook "Events from email".
"""
import smtplib
import sys
from email.message import EmailMessage
from email.utils import format_datetime, make_msgid
from datetime import datetime, timezone

DOITAC_RELAY = "10.77.0.30"


def main():
    to, tag = sys.argv[1], sys.argv[2]
    m = EmailMessage()
    m["From"] = '"Đặt vé Đối tác" <datve@doitac.test>'
    m["To"] = to
    m["Subject"] = f"Xác nhận đặt chỗ PNR{tag}"
    m["Date"] = format_datetime(datetime.now(timezone.utc))
    m["Message-ID"] = make_msgid(domain="doitac.test")
    m.set_content(f"Mã đặt chỗ PNR{tag}: VN213 Hà Nội - TP.HCM, 14/09/2027 08:30.")
    m.add_alternative(f"""<html><body><p>Cảm ơn quý khách. Mã đặt chỗ <b>PNR{tag}</b>.</p>
<script type="application/ld+json">{{"@context":"http://schema.org","@type":"FlightReservation","reservationNumber":"PNR{tag}",
"reservationFor":{{"@type":"Flight","flightNumber":"213","airline":{{"@type":"Airline","name":"Vietnam Airlines","iataCode":"VN"}},
"departureAirport":{{"@type":"Airport","name":"Nội Bài","iataCode":"HAN"}},"departureTime":"2027-09-14T08:30:00+07:00",
"arrivalAirport":{{"@type":"Airport","name":"Tân Sơn Nhất","iataCode":"SGN"}},"arrivalTime":"2027-09-14T10:40:00+07:00"}}}}</script>
</body></html>""", subtype="html")
    with smtplib.SMTP(DOITAC_RELAY, 25, local_hostname="booking.doitac.test", timeout=60) as s:
        s.send_message(m)
    print("sent", m["Message-ID"])


if __name__ == "__main__":
    main()
