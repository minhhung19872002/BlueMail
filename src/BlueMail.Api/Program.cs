using Microsoft.AspNetCore.DataProtection;
using Hangfire;
using System.Net;
using System.Threading.RateLimiting;
using BlueMail.Api.Auth;
using BlueMail.Application;
using BlueMail.Application.Web;
using BlueMail.Infrastructure;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Localization;
using BlueMail.Infrastructure.Security;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Serilog;

InfrastructureServices.UseInvariantProcessCulture();

var builder = WebApplication.CreateBuilder(args);
var settings = BmSettings.Load(builder.Configuration);
// BM_ROLE: "api" serves HTTP only, "worker" runs the background jobs (same image, PROMPT 9), unset/"all" both (dev).
var role = builder.Configuration["BM_ROLE"] is { Length: > 0 } r ? r : "all";
var runJobs = role is "all" or "worker";

builder.AddBlueMailLogging(settings, "api");
builder.Services.AddBlueMailInfrastructure(settings);
builder.Services.AddBlueMailApiFeatures();
BlueMail.Application.Features.Admin.Domains.DomainServiceRegistration.AddBlueMailDomainAdmin(builder.Services, builder.Configuration);
builder.Services.AddScoped<BlueMail.Application.Features.Admin.Domains.MtaStsPolicy>();
// Periodic jobs (purge, blob collection, domain DNS checks) run on Hangfire; the dashboard is for platform admins.
BlueMail.Application.Jobs.JobsRegistration.AddBlueMailHangfire(builder.Services, settings.DbConnection, runServer: runJobs);

// One key ring with BlueID (signed dashboard cookies must read in every API instance).
builder.Services.AddDataProtection().SetApplicationName("bluemail").PersistKeysToDbContext<BlueMail.Infrastructure.Persistence.BlueMailDbContext>()
    .ProtectKeysWithMasterKey(settings); // sealed at rest: a copy of the database alone opens nothing (BUG-239)
var blueId = BlueIdSettings.Load(builder.Configuration);
builder.Services.AddSingleton(blueId);
builder.Services.AddApiAuthentication(settings, blueId);
builder.Services.AddSingleton<IStringLocalizerFactory, JsonStringLocalizerFactory>();

builder.Services.AddControllers()
    .AddJsonOptions(o => WebJson.ConfigureRequests(o.JsonSerializerOptions));
builder.Services.Configure<ApiBehaviorOptions>(o =>
{
    o.SuppressMapClientErrors = true; // MVC's own body has no code and is English only: EmptyAuthProblems writes ours
    o.InvalidModelStateResponseFactory = ctx => AdminCenterContract.IsPath(ctx.HttpContext.Request.Path)
        ? BlueMail.Api.Controllers.AdminCenterValidation.Result(ctx.ModelState) // BlueAdmin contract 3.4: validation_failed with the fields
        : new ObjectResult(Problems.Build(ctx.HttpContext, HttpStatusCode.BadRequest, "bad_request")) { StatusCode = 400, ContentTypes = { "application/problem+json" } };
});
builder.Services.AddSingleton<BlueMail.Scanner.MalwareHashList>();
builder.Services.AddSingleton<BlueMail.Scanner.PatternRuleScanner>();
builder.Services.AddHostedService<BlueMail.Application.Scanning.ScannerFeeds>();
builder.Services.AddSingleton<BlueMail.Application.Scanning.PublicSuffixFeed>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BlueMail.Application.Scanning.PublicSuffixFeed>());
builder.Services.AddSingleton<BlueMail.Scanner.IFileScanner>(sp => new BlueMail.Application.Scanning.BudgetedScanner(BlueMail.Scanner.BlueMailScanners.Create(sp.GetRequiredService<BlueMail.Scanner.MalwareHashList>(), sp.GetRequiredService<BlueMail.Scanner.PatternRuleScanner>())));
builder.Services.AddSignalR().AddJsonProtocol(o => WebJson.Configure(o.PayloadSerializerOptions));
builder.Services.AddHostedService<BlueMail.Api.Realtime.MailEventRelay>();
builder.Services.AddSingleton<BlueMail.Api.Realtime.MailHubConnections>();
builder.Services.AddHostedService<BlueMail.Api.Realtime.MailHubRecheckService>();
builder.Services.AddSingleton<BlueMail.Application.Features.Rules.FilterJobWorker>();
if (runJobs)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BlueMail.Application.Features.Rules.FilterJobWorker>());
}

builder.Services.AddSingleton<BlueMail.Application.Features.Mail.BulkMailJobWorker>();
if (runJobs)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BlueMail.Application.Features.Mail.BulkMailJobWorker>());
}

builder.Services.AddSingleton<BlueMail.Application.Features.Mail.MailMaintenanceWorker>();
if (runJobs)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BlueMail.Application.Features.Mail.MailMaintenanceWorker>());
}

BlueMail.Application.Features.Compliance.ComplianceServiceRegistration.AddBlueMailComplianceAndMigration(builder.Services, builder.Configuration);
if (runJobs)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BlueMail.Application.Features.Migration.ImportWorker>());
}

if (runJobs)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BlueMail.Application.Features.Compliance.ComplianceWorker>());
}

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o => o.SwaggerDoc("v1", new() { Title = "BlueMail API", Version = "v1" }));
builder.Services.AddResponseCompression(o => o.EnableForHttps = true);

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    // Client IP only from configured proxies (PROMPT 8.1), never from arbitrary X-Forwarded-For.
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
    foreach (var cidr in settings.TrustedProxies)
    {
        o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(cidr));
    }
});

// Requests per client IP and minute (PROMPT 8.1). Configurable: offices behind one NAT address, load tests (docs/06 P13-05).
var perMinute = int.TryParse(builder.Configuration["BM_API_RATE_PER_MINUTE"], out var rpm) && rpm > 0 ? rpm : 600;
// Messages and upload chunks held in memory at once (BUG-272, BUG-284), as in the mail processes.
BlueMail.Application.Scanning.MessageMemory.BudgetMb = int.TryParse(builder.Configuration["BM_MESSAGE_MEMORY_MB"], out var budget) && budget > 0 ? budget : 128;
// Large JSON bodies being parsed at once (BUG-304).
builder.Services.AddSingleton(new BlueMail.Application.Web.JsonBodyBudget(
    int.TryParse(builder.Configuration["BM_JSON_BODY_MEMORY_MB"], out var jsonBudget) && jsonBudget > 0 ? jsonBudget : 96));
builder.Services.AddRateLimiter(o =>
{
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
        RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress is { } ip ? BlueMail.Infrastructure.Net.ClientNetwork.Of(ip).ToString() : "unknown", // IPv6 per /64 (BUG-178)
            _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));
    o.OnRejected = (ctx, _) =>
    {
        // Contract 14 (BlueAdmin) and good manners: when to come back.
        var wait = ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? retry : TimeSpan.FromMinutes(1);
        ctx.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new ValueTask(Problems.WriteAsync(ctx.HttpContext, HttpStatusCode.TooManyRequests, "rate_limited"));
    };
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseMiddleware<BlueMail.Api.Auth.AdminCenterVersionHeader>(); // BlueAdmin contract 1: on every answer under /blueadmin, errors too
app.UseSerilogRequestLogging();   // request logging before the exception handler (PROMPT 12)
app.UseMiddleware<ErrorHandlingMiddleware>();
app.UseMiddleware<SecurityHeadersMiddleware>("default-src 'none'; frame-ancestors 'none'");
// The Hangfire dashboard is a page of its own (scripts and styles from /hangfire only, no inline scripts).
app.Use((http, next) =>
{
    if (http.Request.Path.StartsWithSegments(BlueMail.Api.Auth.JobsDashboard.Path))
    {
        http.Response.Headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    }

    return next(http);
});
app.UseResponseCompression();
app.UseMiddleware<NulQueryFilterMiddleware>();
app.UseRateLimiter();

if (!app.Environment.IsProduction())
{
    app.UseSwagger();
}

app.UseMiddleware<EmptyAuthProblems>(); // BlueID's 401/403 carry headers only; BlueMail adds the problem JSON
app.UseMiddleware<BffTokenRelay>(); // the web session's cookie becomes the BlueID access token it holds
app.UseAuthentication();
// Before the gates below: what they refuse with is told in the person's language too.
app.UseRequestLocalization(o =>
{
    o.SetDefaultCulture("en");
    o.SupportedCultures = CultureList.All;
    o.SupportedUICultures = CultureList.All;
    o.FallBackToParentCultures = true;
    o.RequestCultureProviders.Insert(0, new SessionCultureProvider(http =>
        SessionItem.Get(http) is { } s ? (s.State.Locale, s.State.TenantLocale) : null));
    // English unless the person (or the organisation) chose otherwise: the browser's language is not a choice.
    foreach (var accept in o.RequestCultureProviders.OfType<Microsoft.AspNetCore.Localization.AcceptLanguageHeaderRequestCultureProvider>().ToList())
    {
        o.RequestCultureProviders.Remove(accept);
    }
});
app.UseMiddleware<BlueMail.Api.Auth.AdminCenterScopeGate>(); // mail.admin tokens open /blueadmin only, and only they do (docs/00 D42)
app.UseMiddleware<MailboxLockGate>();
app.UseMiddleware<BlueMail.Application.Web.JsonBodyBudgetMiddleware>(); // large JSON bodies of signed-in callers wait for memory (BUG-304)
app.UseAuthorization();

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") }).AllowAnonymous();
// MTA-STS policy (RFC 8461) of every verified customer domain, by Host header (mta-sts.<domain> is a CNAME to us).
app.MapGet("/.well-known/mta-sts.txt", async (HttpContext http, BlueMail.Application.Features.Admin.Domains.MtaStsPolicy policy, CancellationToken ct) =>
    await policy.ForHostAsync(http.Request.Host.Host, ct) is { } text ? Results.Text(text, "text/plain") : Results.NotFound()).AllowAnonymous();
// On-demand certificates for customers' helper hosts (mta-sts./autoconfig./autodiscover.<domain>, CNAMEs to us): the proxy asks
// here first (Caddy on_demand_tls ask, docs/14); not routed from outside.
app.MapGet("/tls/ask", async (string? domain, BlueMail.Application.Features.Admin.Domains.MtaStsPolicy policy, CancellationToken ct) =>
    await policy.AllowsCertificateAsync(domain, ct) ? Results.Ok() : Results.NotFound()).AllowAnonymous();

// Mail program set-up (Thunderbird autoconfig, Outlook autodiscover): public settings, no account data.
var clientConfig = new BlueMail.Application.Features.MailAccess.MailClientConfig(app.Services.GetRequiredService<BmSettings>());
app.MapGet("/.well-known/autoconfig/mail/config-v1.1.xml", (string? emailaddress) => Results.Text(clientConfig.Thunderbird(emailaddress), "application/xml")).AllowAnonymous();
app.MapGet("/mail/config-v1.1.xml", (string? emailaddress) => Results.Text(clientConfig.Thunderbird(emailaddress), "application/xml")).AllowAnonymous();
async Task<IResult> Autodiscover(HttpContext http)
{
    // Request bodies are read asynchronously (sync IO is off) and small.
    using var body = new MemoryStream();
    var buffer = new byte[8192];
    int n;
    while ((n = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0 && body.Length < 64 * 1024)
    {
        body.Write(buffer, 0, n);
    }

    body.Position = 0;
    return Results.Text(clientConfig.Outlook(BlueMail.Application.Features.MailAccess.MailClientConfig.EmailFromOutlookRequest(body)), "application/xml");
}

app.MapPost("/autodiscover/autodiscover.xml", (Delegate)Autodiscover).AllowAnonymous(); // routes ignore case: also /Autodiscover/Autodiscover.xml
app.MapControllers();
app.MapHangfireDashboard(BlueMail.Api.Auth.JobsDashboard.Path, new DashboardOptions
{
    // Only our filter decides (the default one allows local requests, which behind a proxy means everyone).
    Authorization = [],
    AsyncAuthorization = [new BlueMail.Api.Auth.JobsDashboard()],
    AppPath = settings.WebUrl + "/admin/platform",
    DisplayStorageConnectionString = false,
    DashboardTitle = "BlueMail jobs",
}).AllowAnonymous(); // no bearer token in a browser tab: JobsDashboard checks the signed session cookie instead
if (runJobs)
{
    BlueMail.Application.Jobs.JobsRegistration.RegisterRecurring(app.Services.GetRequiredService<IRecurringJobManager>());
}

// The hub opens as a WebSocket without the negotiate POST (and its CSRF header), and the session cookie (SameSite=Lax) goes
// along from every *.<company domain> site: a page of another app there could listen to the user's mail (BUG-270). A browser
// always sends Origin; only the web app's own is taken.
var webOrigin = new Uri(settings.WebUrl).GetLeftPart(UriPartial.Authority);
app.Use((http, next) =>
{
    if (http.Request.Path.StartsWithSegments("/hubs") && http.Request.Headers.Origin is [{ } origin]
        && !string.Equals(origin.TrimEnd('/'), webOrigin, StringComparison.OrdinalIgnoreCase))
    {
        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    return next(http);
});
app.MapHub<BlueMail.Api.Realtime.MailHub>("/hubs/mail");
// BlueID's security events (RFC 8935) and the tenant status question (contract 7.7). Not behind a BlueMail sign-in: the
// package checks BlueID's signature on the SET and on the status token itself.
BlueID.AspNetCore.BlueIdEndpointExtensions.MapBlueIdEvents(app, "/blueid/events").AllowAnonymous();
BlueID.AspNetCore.BlueIdTenantStatusEndpoint.MapBlueIdTenantStatus(app, "/blueid/tenants/{tid}/status").AllowAnonymous();
BlueIdBff.Map(app, settings);

await BlueMail.Api.DatabaseStartup.RunAsync(app.Services, builder.Configuration, settings); // migrations and the platform tenant (docs/13 B7)
app.Run();
