using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueMail.Scanner;

/// <summary>
/// Rich text (layer 4), which opens in Word whatever its extension: templates from the web, DDE fields and embedded objects, as in
/// the newer formats (BUG-442).
/// </summary>
internal static partial class RtfAnalyzer
{
    public static List<ScanFinding> Analyze(string path, string rtf)
    {
        var findings = new List<ScanFinding>();
        ScanStatus? template = null;
        string? target = null;
        var dde = false;
        for (var at = 0; WordRegex().Match(rtf, at) is { Success: true } m;)
        {
            var value = GroupText(rtf, m.Index + m.Length, out at);
            if (m.Groups[1].Value == "fldinst")
            {
                dde |= DdeRegex().IsMatch(value);
            }
            else if (OfficeOpenXml.TemplateRisk(value) is { } risk && !(template >= risk))
            {
                (template, target) = (risk, value);
            }
        }

        if (template is { } severity)
        {
            findings.Add(new ScanFinding(ScanCodes.OfficeRemoteTemplate, severity, path, target));
        }

        if (dde)
        {
            findings.Add(new ScanFinding(ScanCodes.OfficeDde, ScanStatus.Malicious, path));
        }

        if (rtf.Contains("\\objdata", StringComparison.Ordinal))
        {
            findings.Add(new ScanFinding(ScanCodes.OfficeExternalObject, ScanStatus.Suspicious, path, "embedded object"));
        }

        return findings;
    }

    /// <summary>
    /// The text from here to the end of the group, its first 1000 characters: escapes (\'hh, \uN with the characters that stand in
    /// for it) read, other control words and braces left out. The next search starts where the group ended, so each byte is read once.
    /// </summary>
    private static string GroupText(string s, int i, out int end)
    {
        var text = new StringBuilder();
        var (depth, fallback, skip) = (0, 1, 0);
        void Put(char c)
        {
            if (skip > 0)
            {
                skip--;
            }
            else if (text.Length < 1000 && (c >= ' ' || c == '\t'))
            {
                text.Append(c);
            }
        }

        while (i < s.Length)
        {
            var c = s[i++];
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                if (depth-- == 0)
                {
                    i--;
                    break;
                }
            }
            else if (c != '\\' || i >= s.Length)
            {
                if (c is not ('\r' or '\n'))
                {
                    Put(c);
                }
            }
            else if (s[i] == '\'')
            {
                i++;
                if (i + 2 <= s.Length && byte.TryParse(s.AsSpan(i, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b))
                {
                    Put((char)b);
                    i += 2;
                }
            }
            else if (!char.IsAsciiLetter(s[i]))
            {
                if (s[i] is '\\' or '{' or '}')
                {
                    Put(s[i]);
                }

                i++;
            }
            else
            {
                var word = i;
                while (i < s.Length && char.IsAsciiLetter(s[i]))
                {
                    i++;
                }

                var name = s.AsSpan(word, i - word);
                var number = i;
                if (i < s.Length && s[i] == '-')
                {
                    i++;
                }

                while (i < s.Length && char.IsAsciiDigit(s[i]) && i - number < 11)
                {
                    i++;
                }

                var has = int.TryParse(s.AsSpan(number, i - number), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n);
                if (i < s.Length && s[i] == ' ')
                {
                    i++;
                }

                if (has && name is "uc")
                {
                    fallback = Math.Clamp(n, 0, 100);
                }
                else if (has && name is "u")
                {
                    skip = 0;
                    Put((char)(ushort)n);
                    skip = fallback;
                }
            }
        }

        end = i;
        return text.ToString();
    }

    [GeneratedRegex("\\\\(template|fldinst)", RegexOptions.NonBacktracking)]
    private static partial Regex WordRegex();

    [GeneratedRegex("^\\s*DDE(?:AUTO)?\\b", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex DdeRegex();
}
