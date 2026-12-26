namespace BlueMail.Infrastructure.Persistence;

/// <summary>
/// How people read a list of names. The database's own order is that of its bytes (the Alpine image's C library knows no other):
/// "Ánh" and "Đặng" came after "Zoe", capitals before small letters, and a list cut at a number of rows lost those first (BUG-752).
/// Used as <c>OrderBy(x =&gt; EF.Functions.Collate(x.Name, NameOrder.Collation))</c>; no index is built on it, so another ICU version
/// in a later image breaks nothing.
/// </summary>
public static class NameOrder
{
    /// <summary>ICU's Vietnamese order (a ă â … d đ …); names in other languages keep the usual one.</summary>
    public const string Collation = "vi-x-icu";
}
