using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace BlueMail.Application.Web;

/// <summary>
/// The memory the API gives large JSON bodies at once. A body is read whole and parsed before any validator can refuse it: a
/// 30 MB body (Kestrel's default limit) took 87 MB more while it was parsed, so a few such requests of one signed-in person ran
/// the API out of memory for everyone (BUG-304). Large ones take a share first and wait while others hold the budget. It is its
/// own budget, not <see cref="Scanning.MessageMemory"/>: handlers reserve that one, and two shares of one pool held by one request
/// could wait on each other.
/// </summary>
public sealed class JsonBodyBudget : IDisposable
{
    /// <summary>Bodies up to this size need no share.</summary>
    public const long SmallBytes = 1024 * 1024;

    /// <summary>Memory a JSON body takes while it is parsed, per byte (measured 2.9).</summary>
    public const int Factor = 3;

    private const long Unit = 1024 * 1024;
    private readonly SemaphoreSlim _units;
    private readonly SemaphoreSlim _turn = new(1, 1); // shares are taken whole and in turn, as in MessageMemory
    private readonly int _budgetUnits;

    public JsonBodyBudget(int budgetMb)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(budgetMb, 1);
        _budgetUnits = budgetMb;
        _units = new SemaphoreSlim(budgetMb, budgetMb);
    }

    /// <summary>Units held now (tests).</summary>
    public int InUseMb => _budgetUnits - _units.CurrentCount;

    public void Dispose()
    {
        _units.Dispose();
        _turn.Dispose();
    }

    /// <summary>Reserves <paramref name="bytes"/> (at most the whole budget: one body always goes); dispose to give it back.</summary>
    public async Task<IDisposable> ReserveAsync(long bytes, CancellationToken ct)
    {
        var wanted = (int)Math.Min(_budgetUnits, bytes / Unit + (bytes % Unit == 0 ? 0 : 1));
        var taken = 0;
        await _turn.WaitAsync(ct);
        try
        {
            for (; taken < wanted; taken++)
            {
                await _units.WaitAsync(ct);
            }
        }
        catch
        {
            if (taken > 0)
            {
                _units.Release(taken);
            }

            throw;
        }
        finally
        {
            _turn.Release();
        }

        return new Share(_units, wanted);
    }

    private sealed class Share(SemaphoreSlim units, int count) : IDisposable
    {
        private int _count = count;

        public void Dispose()
        {
            var n = Interlocked.Exchange(ref _count, 0);
            if (n > 0)
            {
                units.Release(n);
            }
        }
    }
}

/// <summary>Takes a <see cref="JsonBodyBudget"/> share for a large JSON body of a signed-in caller before the body is read.</summary>
public sealed class JsonBodyBudgetMiddleware(RequestDelegate next, JsonBodyBudget budget)
{
    /// <summary>Kestrel's default limit, for a body without a length when no other limit is known.</summary>
    private const long DefaultLimit = 30_000_000;

    public async Task InvokeAsync(HttpContext http)
    {
        // Anonymous callers are refused by authorization before a body is bound, and the public endpoints that read one are
        // small-bodied (SmallBody, BUG-290): they take no share, so they cannot hold the budget for others either.
        var request = http.Request;
        if (http.User.Identity?.IsAuthenticated != true || !IsJson(request.ContentType))
        {
            await next(http);
            return;
        }

        var length = request.ContentLength
                     ?? (request.Headers.TransferEncoding.Count > 0
                         ? http.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize ?? DefaultLimit
                         : 0);
        if (length <= JsonBodyBudget.SmallBytes)
        {
            await next(http);
            return;
        }

        using var share = await budget.ReserveAsync(length * JsonBodyBudget.Factor, http.RequestAborted);
        await next(http);
    }

    private static bool IsJson(string? contentType)
    {
        if (contentType is null)
        {
            return false;
        }

        var media = contentType.Split(';', 2)[0].Trim();
        return media.Equals("application/json", StringComparison.OrdinalIgnoreCase) || media.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }
}
