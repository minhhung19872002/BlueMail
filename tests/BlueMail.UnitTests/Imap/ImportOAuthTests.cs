using System.Net;
using System.Text;
using BlueMail.Application.Features.Migration;
using BlueMail.Protocols.Imap;
using BlueMail.Protocols.Smtp;
using Microsoft.Extensions.Configuration;

namespace BlueMail.UnitTests.Imap;

/// <summary>Microsoft 365 imports (docs/14 section 9): the XOAUTH2 initial response and the client credentials request.</summary>
public class ImportOAuthTests
{
    private sealed class Recorder(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(Uri Uri, string Form)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.RequestUri!, await request.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static M365AppTokens Tokens(Recorder handler, string? authority = null) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["BM_M365_AUTHORITY"] = authority }).Build())
        {
            BackchannelHandler = handler,
        };

    [Fact]
    public void The_xoauth2_initial_response_is_what_a_server_decodes()
    {
        var response = ImapClient.XOAuth2InitialResponse("nguyễn@contoso.com", "eyJ0.abc-_");
        var decoded = Sasl.XOAuth2(Convert.FromBase64String(response));
        decoded.Should().NotBeNull();
        (decoded!.User, decoded.Secret, decoded.IsBearerToken).Should().Be(("nguyễn@contoso.com", "eyJ0.abc-_", true));
        Encoding.UTF8.GetString(Convert.FromBase64String(response)).Should().Be("user=nguyễn@contoso.com\u0001auth=Bearer eyJ0.abc-_\u0001\u0001");
    }

    [Theory]
    [InlineData("contoso.onmicrosoft.com", true)]
    [InlineData("bluestar.com.vn", true)]
    [InlineData("72f988bf-86f1-41af-91ab-2d7cd011db47", true)]
    [InlineData("../evil", false)]
    [InlineData("contoso.com/../../x", false)]
    [InlineData("contoso", false)]
    [InlineData("contoso.com?x=1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_guid_or_a_domain_name_becomes_the_tenant_path_segment(string? tenant, bool ok) =>
        M365AppTokens.IsTenant(tenant).Should().Be(ok);

    [Fact]
    public async Task The_client_credentials_request_goes_to_the_fixed_authority_with_the_exchange_scope()
    {
        var handler = new Recorder(HttpStatusCode.OK, """{"token_type":"Bearer","expires_in":3599,"access_token":"tok-1"}""");
        (await Tokens(handler).TokenAsync("contoso.onmicrosoft.com", "6f1d2c3b-0000-4000-8000-00000000a365", "s e/c+ret", default)).Should().Be("tok-1");
        var (uri, form) = handler.Calls.Single();
        uri.ToString().Should().Be("https://login.microsoftonline.com/contoso.onmicrosoft.com/oauth2/v2.0/token");
        var fields = System.Web.HttpUtility.ParseQueryString(form);
        (fields["grant_type"], fields["client_id"], fields["client_secret"], fields["scope"]).Should().Be(
            ("client_credentials", "6f1d2c3b-0000-4000-8000-00000000a365", "s e/c+ret", "https://outlook.office365.com/.default"));

        var other = new Recorder(HttpStatusCode.OK, """{"access_token":"tok-2"}""");
        await Tokens(other, "https://login.example.test/").TokenAsync("72f988bf-86f1-41af-91ab-2d7cd011db47", "6f1d2c3b-0000-4000-8000-00000000a365", "x", default);
        other.Calls.Single().Uri.ToString().Should().Be("https://login.example.test/72f988bf-86f1-41af-91ab-2d7cd011db47/oauth2/v2.0/token");
    }

    [Fact]
    public async Task A_refused_application_or_a_bad_tenant_gives_no_token()
    {
        var refused = new Recorder(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""");
        (await Tokens(refused).TokenAsync("contoso.onmicrosoft.com", "6f1d2c3b-0000-4000-8000-00000000a365", "wrong", default)).Should().BeNull();

        var never = new Recorder(HttpStatusCode.OK, """{"access_token":"x"}""");
        (await Tokens(never).TokenAsync("../evil", "6f1d2c3b-0000-4000-8000-00000000a365", "s", default)).Should().BeNull();
        (await Tokens(never).TokenAsync("contoso.onmicrosoft.com", "not-a-guid", "s", default)).Should().BeNull();
        never.Calls.Should().BeEmpty("nothing is sent for a tenant or client id that is not well formed");

        var empty = new Recorder(HttpStatusCode.OK, """{"token_type":"Bearer"}""");
        (await Tokens(empty).TokenAsync("contoso.onmicrosoft.com", "6f1d2c3b-0000-4000-8000-00000000a365", "s", default)).Should().BeNull();
    }
}
