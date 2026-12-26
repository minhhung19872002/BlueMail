using System.Collections.Concurrent;
using System.Text;

namespace BlueMail.Mime;

/// <summary>
/// Character set handling (PROMPT 2.6.1, 0.2). Every encoding of System.Text.Encoding.CodePages is available.
/// Decoding never throws: a wrong or unknown label falls back with a controlled guess - valid UTF-8 first,
/// then the declared charset, then windows-1252 - so no message is lost because of its encoding.
/// </summary>
public static class Charsets
{
    // Must be the first static initializer: later initializers (Latin1Fallback) need the code pages.
    private static readonly bool ProviderRegistered = RegisterProvider();
    private static readonly ConcurrentDictionary<string, Encoding?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Common mislabels and aliases seen in the wild that .NET does not know.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["utf8"] = "utf-8",
        ["unicode-1-1-utf-8"] = "utf-8",
        ["latin1"] = "iso-8859-1",
        ["latin-1"] = "iso-8859-1",
        ["cp1252"] = "windows-1252",
        ["cp1258"] = "windows-1258",
        ["cp1251"] = "windows-1251",
        ["cp1250"] = "windows-1250",
        ["cp1256"] = "windows-1256",
        ["cp936"] = "gbk",
        ["gb_2312-80"] = "gb2312",
        ["x-gbk"] = "gbk",
        ["sjis"] = "shift_jis",
        ["x-sjis"] = "shift_jis",
        ["ks_c_5601-1987"] = "ks_c_5601-1987",
        ["tis620"] = "windows-874",
        ["tis-620"] = "windows-874",
        ["iso-8859-11"] = "windows-874",
        ["x-mac-roman"] = "macintosh",
        ["ansi_x3.4-1968"] = "us-ascii",
        ["x-cp1252"] = "windows-1252",
        ["cp1253"] = "windows-1253",
        ["cp1254"] = "windows-1254",
        ["cp1255"] = "windows-1255",
        ["cp1257"] = "windows-1257",
        ["cp932"] = "shift_jis",
        ["ms932"] = "shift_jis",
        ["windows-31j"] = "shift_jis",
        ["cp949"] = "ks_c_5601-1987",
        ["ms949"] = "ks_c_5601-1987",
        ["windows-949"] = "ks_c_5601-1987",
        ["uhc"] = "ks_c_5601-1987",
        ["ms936"] = "gbk",
        ["cp950"] = "big5",
        ["iso-2022-jp-1"] = "iso-2022-jp",
        ["iso-2022-jp-2"] = "iso-2022-jp",
        ["iso-2022-jp-3"] = "iso-2022-jp",
        ["iso-2022-jp-ms"] = "iso-2022-jp",
        ["cp50220"] = "iso-2022-jp",
        ["cp50221"] = "iso-2022-jp",
        ["iso88591"] = "iso-8859-1",
        ["8859-1"] = "iso-8859-1",
        ["iso88592"] = "iso-8859-2",
        ["iso8859-5"] = "iso-8859-5",
        ["iso8859-7"] = "iso-8859-7",
        ["iso8859-9"] = "iso-8859-9",
        ["iso8859-13"] = "iso-8859-13",
        ["iso8859-15"] = "iso-8859-15",
        ["win-1251"] = "windows-1251",
        ["win1251"] = "windows-1251",
        ["koi8_r"] = "koi8-r",
        ["cp874"] = "windows-874",
        ["866"] = "ibm866",
        ["csibm866"] = "ibm866",
    };

    private static bool RegisterProvider()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return true;
    }

    /// <summary>True once the code-page provider is registered (always, after type initialisation).</summary>
    public static bool CodePagesAvailable => ProviderRegistered;

    public static Encoding Utf8 => Encoding.UTF8;

    public static Encoding Latin1Fallback { get; } = GetEncoding("windows-1252")
        ?? throw new InvalidOperationException("windows-1252 is not available.");

    /// <summary>Encoding for a MIME charset label, or null when unknown.</summary>
    public static Encoding? GetEncoding(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return null;
        }

        var key = label.Trim().Trim('"');
        if (key.Length > MaxLabelLength)
        {
            return null; // no charset has such a name; never remembered (BUG-332)
        }

        if (Cache.TryGetValue(key, out var hit))
        {
            return hit;
        }

        var resolved = Resolve(key);
        if (Cache.Count < MaxCachedLabels)
        {
            Cache.TryAdd(key, resolved); // labels are the sender's text: a full cache answers without remembering more
        }

        return resolved;

        static Encoding? Resolve(string name)
        {
            if (Aliases.TryGetValue(name, out var real))
            {
                name = real;
            }

            try
            {
                // Replacement fallbacks: invalid bytes become U+FFFD instead of throwing.
                return Encoding.GetEncoding(name, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return null; // unknown label, or disabled by .NET (UTF-7)
            }
        }
    }

    /// <summary>
    /// The encoding to read text with: programs of Windows write their quotes, dashes and the euro sign (0x80-0x9F) under the label of
    /// the smaller charset, so us-ascii and iso-8859-1 are read as windows-1252 and iso-8859-9 as windows-1254, as browsers do
    /// (WHATWG Encoding). There they were control characters or question marks.
    /// </summary>
    internal static Encoding? ForReading(string? label) => GetEncoding(label) switch
    {
        { CodePage: 20127 or 28591 } => Latin1Fallback,
        { CodePage: 28599 } => GetEncoding("windows-1254"),
        var e => e,
    };

    /// <summary>The most labels the process remembers (real charsets are a few dozen; the rest is strangers' junk).</summary>
    internal const int MaxCachedLabels = 1024;

    /// <summary>
    /// The longest label looked up. The longest name .NET knows has 45 characters; a Content-Type charset parameter has no length
    /// of its own, so 1024 cached labels of a stranger's kilobytes each stayed in the MX process for good (BUG-332).
    /// </summary>
    internal const int MaxLabelLength = 64;

    internal static int CachedLabels => Cache.Count;

    public static bool IsValidUtf8(ReadOnlySpan<byte> bytes) => System.Text.Unicode.Utf8.IsValid(bytes);

    public static bool IsAscii(ReadOnlySpan<byte> bytes) => System.Text.Ascii.IsValid(bytes);

    /// <summary>
    /// Decodes bytes labelled with <paramref name="label"/>. Bytes that are valid UTF-8 (and not pure ASCII) are
    /// decoded as UTF-8 when the label is missing, unknown or a single-byte/ASCII label they contradict.
    /// </summary>
    public static string Decode(ReadOnlySpan<byte> bytes, string? label, out bool guessed)
    {
        guessed = false;
        var declared = ForReading(label);
        var ascii = IsAscii(bytes);
        if (ascii)
        {
            if (declared is not null && !IsAsciiCompatible(declared))
            {
                return declared.GetString(bytes); // e.g. ISO-2022-JP, ISO-2022-KR, HZ: 7-bit but not ASCII text
            }

            return Encoding.ASCII.GetString(bytes);
        }

        if (declared is not null && declared.CodePage == 65001)
        {
            return declared.GetString(bytes);
        }

        var utf8 = IsValidUtf8(bytes);
        if (declared is null || (utf8 && declared.IsSingleByte))
        {
            guessed = declared is null || !string.IsNullOrEmpty(label);
            return utf8 ? StrictUtf8.GetString(bytes) : Latin1Fallback.GetString(bytes);
        }

        return declared.GetString(bytes);
    }

    public static string Decode(ReadOnlySpan<byte> bytes, string? label) => Decode(bytes, label, out _);

    private static bool IsAsciiCompatible(Encoding e) => e.CodePage is not (50220 or 50221 or 50222 or 50225 or 50227 or 52936 or 65000 or 1200 or 1201 or 12000 or 12001);
}
