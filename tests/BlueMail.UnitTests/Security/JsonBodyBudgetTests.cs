using System.Security.Claims;
using BlueMail.Application.Web;
using Microsoft.AspNetCore.Http;

namespace BlueMail.UnitTests.Security;

/// <summary>Large JSON bodies of signed-in callers wait for memory before they are read (BUG-304).</summary>
public class JsonBodyBudgetTests
{
    private static DefaultHttpContext Request(long? length, string contentType = "application/json; charset=utf-8", bool signedIn = true)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "PUT";
        http.Request.ContentType = contentType;
        http.Request.ContentLength = length;
        http.User = signedIn ? new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "u")], "test")) : new ClaimsPrincipal(new ClaimsIdentity());
        return http;
    }

    [Fact]
    public async Task A_large_json_body_waits_while_the_budget_is_held()
    {
        using var budget = new JsonBodyBudget(16);
        var reached = 0;
        var middleware = new JsonBodyBudgetMiddleware(_ => { Interlocked.Increment(ref reached); return Task.CompletedTask; }, budget);
        var held = await budget.ReserveAsync(long.MaxValue, default);
        var run = middleware.InvokeAsync(Request(5_000_000));
        await Task.Delay(300);
        run.IsCompleted.Should().BeFalse("a 5 MB body needs 15 MB of the budget");
        reached.Should().Be(0);

        // Small bodies, other media types and anonymous callers pass while it is held.
        await middleware.InvokeAsync(Request(100_000)).WaitAsync(TimeSpan.FromSeconds(2));
        await middleware.InvokeAsync(Request(5_000_000, "multipart/form-data; boundary=x")).WaitAsync(TimeSpan.FromSeconds(2));
        await middleware.InvokeAsync(Request(5_000_000, signedIn: false)).WaitAsync(TimeSpan.FromSeconds(2));
        reached.Should().Be(3);

        held.Dispose();
        await run.WaitAsync(TimeSpan.FromSeconds(2));
        reached.Should().Be(4);
        budget.InUseMb.Should().Be(0, "the share is given back after the request");
    }

    [Fact]
    public async Task A_json_body_without_a_length_takes_the_share_of_its_limit()
    {
        using var budget = new JsonBodyBudget(200);
        var inUse = 0;
        var middleware = new JsonBodyBudgetMiddleware(_ => { inUse = budget.InUseMb; return Task.CompletedTask; }, budget);
        var http = Request(null, "application/merge-patch+json");
        http.Request.Headers.TransferEncoding = "chunked";
        await middleware.InvokeAsync(http);
        inUse.Should().BeGreaterThanOrEqualTo(30_000_000 * JsonBodyBudget.Factor / (1024 * 1024));
        budget.InUseMb.Should().Be(0);
    }
}
