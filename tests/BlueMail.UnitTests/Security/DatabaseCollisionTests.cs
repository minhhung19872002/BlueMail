using BlueMail.Application.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace BlueMail.UnitTests.Security;

/// <summary>
/// BUG-583: two requests that collided in the database (unique index, deadlock, serialization) answered 500 "something went wrong". It is
/// 503 with a stable code: the same request works a moment later, and the offline queue drops a write only on 4xx.
/// </summary>
public class DatabaseCollisionTests
{
    private static PostgresException Pg(string state) => new("collision", "ERROR", "ERROR", state);

    private static async Task<(int Status, string Body, string RetryAfter)> Answer(Exception thrown)
    {
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();
        await new ErrorHandlingMiddleware(_ => throw thrown, NullLogger<ErrorHandlingMiddleware>.Instance).InvokeAsync(http);
        http.Response.Body.Position = 0;
        return (http.Response.StatusCode, await new StreamReader(http.Response.Body).ReadToEndAsync(), http.Response.Headers.RetryAfter.ToString());
    }

    [Theory]
    [InlineData("23505")]
    [InlineData("40P01")]
    [InlineData("40001")]
    public async Task A_collision_asks_to_try_again(string state)
    {
        foreach (var e in new Exception[] { Pg(state), new DbUpdateException("x", Pg(state)), new InvalidOperationException("transient", new DbUpdateException("x", Pg(state))) })
        {
            var (status, body, retry) = await Answer(e);
            status.Should().Be(503);
            body.Should().Contain("\"try_again\"").And.NotContain("collision");
            retry.Should().Be("1");
        }
    }

    [Fact]
    public async Task Other_database_errors_stay_internal_errors()
    {
        (await Answer(new DbUpdateException("x", Pg("23502")))).Status.Should().Be(500);
        (await Answer(new InvalidOperationException("x"))).Status.Should().Be(500);
    }
}
