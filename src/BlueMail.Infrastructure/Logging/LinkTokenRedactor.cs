using System.Text.RegularExpressions;
using Serilog.Core;
using Serilog.Events;

namespace BlueMail.Infrastructure.Logging;

/// <summary>
/// Links that carry their own credential in the path (published calendars, large files, confidential messages, content links,
/// data export downloads) must not reach the logs whole: anyone reading a log file or logs.app_logs could open them (BUG-247).
/// ASP.NET puts RequestPath on every event of a request (log scope), so the property is rewritten on every event, not only
/// on the request summary line.
/// </summary>
public sealed partial class LinkTokenRedactor : ILogEventEnricher
{
    public const string Mask = "***";

    private static readonly string[] Properties = ["RequestPath", "Path"];

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var name in Properties)
        {
            if (logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: string path } && Redact(path) is { } safe)
            {
                logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty(name, safe));
            }
        }
    }

    /// <summary>The path with the token segment masked, or null when the path carries no token.</summary>
    public static string? Redact(string path)
    {
        var m = TokenRoute().Match(path);
        return m.Success ? m.Groups["route"].Value + "/" + Mask + m.Groups["rest"].Value : null;
    }

    // The token is one path segment; a calendar feed's ends in ".ics".
    [GeneratedRegex(@"^(?<route>/api/v1/(?:mail/(?:p|img)|calendar/feed|files|confidential|exports/d))/[^/]+(?<rest>/.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenRoute();
}
