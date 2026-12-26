using System.Globalization;
using System.Net;
using BlueMail.Application;
using BlueMail.Application.Features.Sending;
using BlueMail.Dns;
using BlueMail.Infrastructure;
using BlueMail.Infrastructure.Configuration;
using BlueMail.MailStore;
using BlueMail.Outbound;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

InfrastructureServices.UseInvariantProcessCulture();

var builder = WebApplication.CreateBuilder(args);
var settings = BmSettings.Load(builder.Configuration);
var cfg = builder.Configuration;

int Int(string name, int fallback) => int.TryParse(cfg[name], NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : fallback;
// Large messages at once share this much memory (BUG-273).
BlueMail.Application.Scanning.MessageMemory.BudgetMb = Int("BM_MESSAGE_MEMORY_MB", 128);

builder.AddBlueMailLogging(settings, "outbound");
builder.Services.AddBlueMailInfrastructure(settings);
builder.Services.AddServiceHeartbeat(BlueMail.Infrastructure.Health.MailComponents.Delivery); // status for the admin center (docs/00 D42)
builder.Services.AddBlueMailMailStore();      // not ApplicationCore: provisioning needs ASP.NET Identity (BUG-002)
builder.Services.AddBlueMailSendingCore();
BlueMail.Application.Scanning.MessageScan.AddBlueMailScanner(builder.Services); // the dispatcher scans what it delivers here (BUG-267)

var dnsServers = (cfg["BM_DNS_SERVERS"] ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(s => IPEndPoint.TryParse(s, out var ep) ? (ep.Port == 0 ? new IPEndPoint(ep.Address, 53) : ep) : null)
    .Where(e => e is not null).Select(e => e!).ToList();
if (dnsServers.Count == 0)
{
    dnsServers = File.Exists("/etc/resolv.conf")
        ? File.ReadLines("/etc/resolv.conf").Where(l => l.StartsWith("nameserver", StringComparison.Ordinal))
            .Select(l => IPAddress.TryParse(l["nameserver".Length..].Trim(), out var a) ? new IPEndPoint(a, 53) : null)
            .Where(e => e is not null).Select(e => e!).ToList()
        : throw new InvalidOperationException("BM_DNS_SERVERS is required on this platform.");
}

builder.Services.AddSingleton(new DnsClient(new DnsClientOptions { Servers = dnsServers }));
builder.Services.AddSingleton<MxResolver>();
// MTA-STS policies are fetched with certificate validation and without redirects (RFC 8461 3.3).
builder.Services.AddSingleton(sp =>
{
    // The host comes from the recipient's domain: public addresses only, as every fetch of a stranger's URL (SafeHttpFetcher).
    var http = new HttpClient(BlueMail.Infrastructure.Net.SafeHttpFetcher.PublicOnlyHandler()) { MaxResponseContentBufferSize = MtaStsResolver.MaxPolicyBytes };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("BlueMail-MTA-STS/1.0");
    return new MtaStsResolver(sp.GetRequiredService<DnsClient>(), http);
});
builder.Services.AddSingleton(new OutboundOptions
{
    Helo = cfg["BM_OUTBOUND_HELO"] ?? settings.MailHostname,
    SmtpPort = Int("BM_OUTBOUND_PORT", 25),
    BatchSize = Int("BM_OUTBOUND_BATCH", 100),
    MaxParallelDomains = Int("BM_OUTBOUND_PARALLEL", 32),
    UseIpv6 = cfg["BM_OUTBOUND_IPV6"] == "true",
    Smarthost = string.IsNullOrWhiteSpace(cfg["BM_SMARTHOST"]) ? null : cfg["BM_SMARTHOST"],
    Dane = cfg["BM_DANE"] != "off",
    AllowPrivateMx = cfg["BM_OUTBOUND_PRIVATE_MX"] == "allow", // dev networks only (BUG-309)
});
// Extra DNSSEC trust anchors (privately signed zones, e.g. the dev doitac.test): "zone keytag alg digesttype hex; ...".
builder.Services.AddSingleton(sp => new DnssecValidator(sp.GetRequiredService<DnsClient>())
{
    ExtraAnchors = DnssecAnchors.Parse(cfg["BM_DNSSEC_ANCHORS"]),
});
builder.Services.AddSingleton<SendingIps>();
// rua=https://… is the recipient domain owner's choice: public addresses only, no redirects (SafeHttpFetcher).
builder.Services.AddHttpClient("tlsrpt", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(30);
        c.MaxResponseContentBufferSize = 64 * 1024; // the answer is not needed; never buffer much of it (BUG-302)
    })
    .ConfigurePrimaryHttpMessageHandler(() => BlueMail.Infrastructure.Net.SafeHttpFetcher.PublicOnlyHandler());
builder.Services.AddSingleton<TlsReportSender>();
builder.Services.AddSingleton<DmarcReportSender>();
builder.Services.AddSingleton<DeliveryWorker>();
builder.Services.AddHostedService<OutboundLoop>();
// Messages on their way are finished first (OutboundOptions.StopGrace); compose gives the container 60 s.
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(55));
builder.Services.AddHostedService<SampleMail>(); // only with BM_SEED_SAMPLE_DATA=true

var healthPort = Int("BM_HEALTH_PORT", 8080);
builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(healthPort));

var app = builder.Build();
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });
app.Run();

/// <summary>
/// Submits due sends, delivers due queue entries and sends reports, each in a loop of its own, so that none waits for another: mail to a
/// colleague waited for the slowest server outside. A loop sleeps briefly only when there was nothing to do.
/// </summary>
internal sealed class OutboundLoop(OutgoingDispatcher dispatcher, DeliveryWorker worker, TlsReportSender reports, DmarcReportSender dmarcReports,
    ILogger<OutboundLoop> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextReports = DateTimeOffset.UtcNow.AddMinutes(1);
        return Task.WhenAll(
            LoopAsync([dispatcher.RunOnceAsync], log, stoppingToken),
            DeliverAsync(worker.StartAsync, log, stoppingToken),
            LoopAsync([async ct =>
            {
                if (DateTimeOffset.UtcNow < nextReports)
                {
                    return 0;
                }

                nextReports = DateTimeOffset.UtcNow.AddHours(1); // yesterday's TLS and DMARC reports go out in the first hour of the day
                await RoundAsync([reports.RunOnceAsync, dmarcReports.RunOnceAsync], log, ct);
                return 0;
            }], log, stoppingToken));
    }

    internal static async Task LoopAsync(IReadOnlyList<Func<CancellationToken, Task<int>>> steps, ILogger log, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (await RoundAsync(steps, log, ct) == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }

    /// <summary>Starts deliveries as they become due; at the stop it waits for those being finished.</summary>
    internal static async Task DeliverAsync(Func<CancellationToken, Task<(int Count, Task Done)>> start, ILogger log, CancellationToken ct)
    {
        var running = new List<Task>();
        try
        {
            await LoopAsync([async token =>
            {
                running.RemoveAll(t => t.IsCompleted);
                var (count, done) = await start(token);
                running.Add(done);
                return count;
            }], log, ct);
        }
        finally
        {
            await Task.WhenAll(running).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Every step of a round runs, whatever happened to those before it: a send that failed ended the round, and with enough of them the
    /// queue to the outside hardly moved (BUG-507).
    /// </summary>
    internal static async Task<int> RoundAsync(IEnumerable<Func<CancellationToken, Task<int>>> steps, ILogger log, CancellationToken ct)
    {
        var busy = 0;
        foreach (var step in steps)
        {
            try
            {
                busy += await step(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(e, "Outbound loop step failed; retrying");
            }
        }

        return busy;
    }
}
