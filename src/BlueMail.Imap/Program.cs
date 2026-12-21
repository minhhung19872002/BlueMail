using System.Globalization;
using BlueMail.Application.Features.BlueId;
using BlueMail.Application.Features.MailAccess;
using BlueMail.Imap;
using BlueMail.Infrastructure;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Net;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

// BlueMail.Imap (PROMPT 13, phase 11): IMAP for mail programs, ports 143 (STARTTLS) and 993 (implicit TLS).
InfrastructureServices.UseInvariantProcessCulture();

var builder = WebApplication.CreateBuilder(args);
var settings = BmSettings.Load(builder.Configuration);
var cfg = builder.Configuration;

int Int(string name, int fallback) => int.TryParse(cfg[name], NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : fallback;
// Large messages at once share this much memory (BUG-272).
BlueMail.Application.Scanning.MessageMemory.BudgetMb = Int("BM_MESSAGE_MEMORY_MB", 128);

builder.AddBlueMailLogging(settings, "imap");
builder.Services.AddBlueMailInfrastructure(settings);
builder.Services.AddServiceHeartbeat(BlueMail.Infrastructure.Health.MailComponents.Imap); // status for the admin center (docs/00 D42)
builder.Services.AddBlueMailMailStore();
builder.Services.AddBlueMailBlueId(BlueIdSettings.Load(cfg)); // app passwords and tokens are BlueID's (docs/13 3.5)

builder.Services.AddSingleton<MailLoginService>();
builder.Services.AddSingleton<ImapSessionRegistry>();
builder.Services.AddHostedService<ImapRecheckService>(); // access checked again every few minutes, not only on a message (BUG-383)
// APPENDed mail is scanned (BUG-266): in a shared mailbox other people read it.
BlueMail.Application.Scanning.MessageScan.AddBlueMailScanner(builder.Services);
var hostname = cfg["BM_IMAP_HOSTNAME"] ?? "imap." + settings.MailHostname[(settings.MailHostname.IndexOf('.', StringComparison.Ordinal) + 1)..];
builder.Services.AddSingleton(sp => new ServerCertificate(cfg, hostname, sp.GetRequiredService<ILogger<ServerCertificate>>()));
builder.Services.AddSingleton(new ImapServerOptions
{
    Hostname = hostname,
    MaxAppendBytes = Int("BM_MAX_MESSAGE_MB", 50) * 1024L * 1024,
    Trace = cfg["BM_IMAP_TRACE"] is "1" or "true",
    // Messages selected folders hold in memory at once, and one person's part (BUG-308).
    MaxConnectionsPerUser = Int("BM_IMAP_MAX_CONNECTIONS_PER_USER", 30), // BUG-313
    SelectedRows = new SelectedRows(Int("BM_IMAP_SELECTED_ROWS", 1_500_000), Int("BM_IMAP_SELECTED_ROWS_PER_USER", 500_000)),
});
// A connection not yet signed in holds 20-140 KB (TLS, reader, pipes; measured on the dev container): at the upper end 5000 of them,
// from a hundred addresses, need more than the 384 MiB container (BUG-299). 1500 fit beside the message budget; raise both together.
builder.Services.AddSingleton(new ImapLimits(Int("BM_IMAP_MAX_CONNECTIONS", 1500), Int("BM_IMAP_MAX_CONNECTIONS_PER_IP", 50)));

builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenAnyIP(Int("BM_IMAP_PORT", 143), l => l.UseConnectionHandler<StartTlsImap>());
    k.ListenAnyIP(Int("BM_IMAPS_PORT", 993), l => l.UseConnectionHandler<ImplicitTlsImap>());
    k.ListenAnyIP(Int("BM_HEALTH_PORT", 8080));
});

var app = builder.Build();
_ = app.Services.GetRequiredService<ImapSessionRegistry>(); // subscribe before the first connection
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });
app.Run();
