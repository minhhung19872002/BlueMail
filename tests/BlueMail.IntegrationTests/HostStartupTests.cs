using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using BlueMail.Application.Features.BlueId;
using BlueMail.Infrastructure;
using BlueMail.Infrastructure.Configuration;
using BlueMail.MailStore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>
/// The Development environment validates the whole DI graph at start (ValidateOnBuild). A service that
/// cannot be built must fail here, not on a developer's machine (docs/08 BUG-002). Starting BlueID a second
/// time also proves migrations and seeding are idempotent.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class HostStartupTests(StackFixture stack)
{

    [Fact]
    public void Api_starts_with_full_DI_validation()
    {
        using var factory = new WebApplicationFactory<BlueMail.Api.ApiAssemblyMarker>().WithWebHostBuilder(b => stack.WithBlueId(b.UseEnvironment("Development")));
        var act = () =>
        {
            using var scope = factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Users.UserProvisioning>();
        };
        act.Should().NotThrow();
    }

    /// <summary>BUG-077: the requests per client IP and minute come from BM_API_RATE_PER_MINUTE; past them, 429 with Retry-After.</summary>
    [Fact]
    public async Task The_request_limit_per_client_is_configurable_and_says_when_to_come_back()
    {
        using var factory = new WebApplicationFactory<BlueMail.Api.ApiAssemblyMarker>()
            .WithWebHostBuilder(b => stack.WithBlueId(b.UseEnvironment("Testing")).UseSetting("BM_API_RATE_PER_MINUTE", "3"));
        using var client = factory.CreateClient();
        for (var i = 0; i < 3; i++)
        {
            (await client.GetAsync("/health")).StatusCode.Should().Be(System.Net.HttpStatusCode.OK, $"request {i + 1} of 3");
        }

        using var refused = await client.GetAsync("/health");
        refused.StatusCode.Should().Be(System.Net.HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter!.Delta!.Value.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(1));
        (await refused.Content.ReadAsStringAsync()).Should().Contain("rate_limited");
    }

    /// <summary>
    /// The IMAP process registers only the infrastructure, the store and BlueID (no sending core): everything BlueID's
    /// registration brings must resolve from that (BUG-131: the directory mirror needed the DKIM key service and IMAP did not start).
    /// </summary>
    [Fact]
    public void BlueId_services_resolve_with_only_the_infrastructure_and_the_store_as_in_the_IMAP_process()
    {
        _ = stack.Api; // the environment of the stack is set
        var config = new ConfigurationBuilder().AddEnvironmentVariables().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BM_BLUEID_ISSUER"] = FakeBlueId.Issuer,
            ["BM_BLUEID_RESOURCE"] = FakeBlueId.MailResource,
            ["BM_BLUEID_KEY_FILE"] = FakeBlueId.WriteClientKey(),
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddBlueMailInfrastructure(BmSettings.Load(config));
        services.AddBlueMailMailStore();
        services.AddBlueMailBlueId(BlueIdSettings.Load(config));
        var act = () =>
        {
            using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            using var scope = provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<BlueIdDirectorySync>();
        };
        act.Should().NotThrow();
    }
}
