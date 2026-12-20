namespace BlueMail.MailStore.Search;

/// <summary>
/// Searches of one person that run in the database at once, and how long one may run. Text conditions are LIKE scans over
/// the whole mailbox (to:/cc: conditions unpack every address list): 250 of them in one query ran for minutes on a mailbox of
/// 6000 messages, and the API's 600 requests a minute let one person keep the shared database busy for everyone (BUG-316).
/// A search waits for one of its person's places; it is stopped after <see cref="Timeout"/> and answered "search_too_slow".
/// </summary>
public static class SearchGate
{
    public const int PerPerson = 2;

    private static readonly PersonGate Gate = new(PerPerson);

    public static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Searches of <paramref name="person"/> waiting or running (tests).</summary>
    public static int HoldersOf(Guid person) => Gate.HoldersOf(person);

    public static Task<IDisposable> EnterAsync(Guid person, CancellationToken ct) => Gate.EnterAsync(person, ct);

    /// <summary>True for the database command time limit (Npgsql cancels the statement on the server).</summary>
    public static bool IsTimeout(Exception e) => e is Npgsql.NpgsqlException { InnerException: TimeoutException };
}

/// <summary>A search stopped at <see cref="SearchGate.Timeout"/>.</summary>
public sealed class SearchTooSlowException(Exception inner) : Exception("The search took too long.", inner);
