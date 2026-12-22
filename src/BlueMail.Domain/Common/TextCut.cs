using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace BlueMail.Domain.Common;

/// <summary>
/// Cuts text to a column's length without splitting a surrogate pair: half an emoji is not valid text, PostgreSQL's
/// driver refuses it, and the whole message or request failed (BUG-455).
/// </summary>
public static class TextCut
{
    /// <summary>At most <paramref name="max"/> UTF-16 units of <paramref name="s"/>.</summary>
    [return: NotNullIfNotNull(nameof(s))]
    public static string? At(string? s, int max) =>
        s is null || s.Length <= max ? s : s[..(max > 0 && char.IsHighSurrogate(s[max - 1]) && char.IsLowSurrogate(s[max]) ? max - 1 : max)];

    /// <summary>Longest text in a B-tree index, in UTF-8 bytes: an entry has at most 2704, other key columns included.</summary>
    public const int MaxIndexedBytes = 2000;

    /// <summary>As <see cref="At"/>, and at most <see cref="MaxIndexedBytes"/> bytes in UTF-8.</summary>
    [return: NotNullIfNotNull(nameof(s))]
    public static string? ForIndex(string? s, int max)
    {
        var cut = At(s, max);
        if (cut is null || Encoding.UTF8.GetByteCount(cut) <= MaxIndexedBytes)
        {
            return cut;
        }

        var bytes = 0;
        var length = 0;
        foreach (var r in cut.EnumerateRunes())
        {
            bytes += r.Utf8SequenceLength;
            if (bytes > MaxIndexedBytes)
            {
                break;
            }

            length += r.Utf16SequenceLength;
        }

        return cut[..length];
    }
}
