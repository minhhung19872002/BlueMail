using System.Globalization;

namespace BlueMail.Infrastructure.Localization;

/// <summary>Dates written into mail that goes out.</summary>
public static class MailDates
{
    /// <summary>
    /// The date in the culture's own way with plain spaces, as Outlook writes it: from ICU 72 on (the server's Linux image) "2:32 PM"
    /// has a narrow no-break space (U+202F), which searching for the typed text does not find and older mail programs show as a box.
    /// </summary>
    public static string ForMail(this DateTimeOffset date, string format, CultureInfo culture) =>
        date.ToString(format, culture).Replace('\u202F', ' ');
}
