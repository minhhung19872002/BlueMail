using System.Globalization;
using System.Text;
using BlueMail.Mime;

namespace BlueMail.Application.Common;

/// <summary>
/// The text of a file a person uploads (contacts, lists of people). Outlook, and Excel's plain "CSV", write it in the code page of the
/// person's Windows, not in UTF-8: read as UTF-8 every accented letter was lost and saved as "�" (BUG-754).
/// </summary>
public static class UploadedText
{
    public static async Task<string> ReadAsync(Stream file, CultureInfo culture, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        return Decode(ms.GetBuffer().AsSpan(0, (int)ms.Length), culture);
    }

    /// <summary>
    /// A byte order mark decides (Excel's "Unicode text" is UTF-16); then UTF-8, also with a few broken bytes in it; otherwise the code
    /// page Windows uses for the person's language. That of Vietnamese writes tones as separate characters: composed here.
    /// </summary>
    public static string Decode(ReadOnlySpan<byte> bytes, CultureInfo culture)
    {
        if (bytes is [0xFF, 0xFE, ..])
        {
            return Encoding.Unicode.GetString(bytes[2..]);
        }

        if (bytes is [0xFE, 0xFF, ..])
        {
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        }

        if (bytes is [0xEF, 0xBB, 0xBF, ..])
        {
            return Encoding.UTF8.GetString(bytes[3..]);
        }

        var text = Encoding.UTF8.GetString(bytes);
        if (Charsets.IsValidUtf8(bytes))
        {
            return text;
        }

        var (read, broken) = (0, 0);
        foreach (var c in text)
        {
            if (c == '\uFFFD')
            {
                broken++;
            }
            else if (c > '\u007F')
            {
                read++;
            }
        }

        return read > broken ? text
            : (Charsets.GetEncoding("windows-" + culture.TextInfo.ANSICodePage) ?? Charsets.GetEncoding(culture.TextInfo.ANSICodePage switch
            {
                932 => "shift_jis", 936 => "gb2312", 949 => "ks_c_5601-1987", 950 => "big5", _ => null,
            }) ?? Charsets.Latin1Fallback).GetString(bytes).Normalize(NormalizationForm.FormC);
    }
}
