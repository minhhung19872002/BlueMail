namespace BlueMail.Application.Common;

/// <summary>Page of an admin list (PROMPT 5). Lists are always ordered with a unique key last.</summary>
public sealed record Paged<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

public static class Paging
{
    public const int MaxPageSize = 200;

    /// <summary>The highest page whose offset, (page - 1) * MaxPageSize, still fits an int (BUG-161).</summary>
    public const int MaxPage = (int.MaxValue / MaxPageSize) + 1;

    public static (int Page, int Size) Clamp(int page, int pageSize) =>
        (Math.Clamp(page, 1, MaxPage), Math.Clamp(pageSize, 1, MaxPageSize));
}
