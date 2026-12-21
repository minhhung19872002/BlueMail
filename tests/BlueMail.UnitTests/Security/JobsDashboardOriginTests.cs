using BlueMail.Api.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BlueMail.UnitTests.Security;

public sealed class JobsDashboardOriginTests
{
    private static HttpRequest Request(string method, string? fetchSite, string? origin)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("mail.bluestar.example");
        if (fetchSite is not null)
        {
            http.Request.Headers["Sec-Fetch-Site"] = fetchSite;
        }

        if (origin is not null)
        {
            http.Request.Headers.Origin = origin;
        }

        return http.Request;
    }

    /// <summary>
    /// BUG-404: the dashboard ticket cookie is SameSite=Strict, which another app's page on the same site (*.company domain) still
    /// sends: its form could retry, delete or trigger jobs. Changes are taken only from the dashboard's own pages.
    /// </summary>
    [Theory]
    [InlineData("GET", "same-site", "https://other.bluestar.example", true)] // reading stays as it was
    [InlineData("POST", "same-origin", "https://mail.bluestar.example", true)]
    [InlineData("POST", null, null, true)] // not a browser: no cookie of a victim to ride on
    [InlineData("POST", "same-site", "https://other.bluestar.example", false)]
    [InlineData("POST", "cross-site", "https://evil.example", false)]
    [InlineData("POST", null, "https://other.bluestar.example", false)]
    [InlineData("POST", "none", null, false)]
    public void Changes_come_only_from_the_dashboards_own_pages(string method, string? fetchSite, string? origin, bool allowed) =>
        JobsDashboard.SameOriginOrRead(Request(method, fetchSite, origin)).Should().Be(allowed);
}
