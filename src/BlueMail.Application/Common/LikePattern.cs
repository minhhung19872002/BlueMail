namespace BlueMail.Application.Common;

/// <summary>
/// Search text as a pattern for <c>EF.Functions.ILike(value, pattern, LikePattern.Escape)</c>. The escape character must be named:
/// without it Npgsql writes <c>ESCAPE ''</c>, and "john_doe" or "100%" was looked for with a backslash in it and never found (BUG-676).
/// </summary>
public static class LikePattern
{
    public const string Escape = "\\";

    public static string Contains(string text) => "%" + text.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
}
