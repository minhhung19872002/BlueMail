using BlueMail.Infrastructure.Logging;
using Serilog;
using Serilog.Context;
using Serilog.Core;
using Serilog.Events;

namespace BlueMail.UnitTests.Security;

public class LinkTokenRedactorTests
{
    private sealed class Collect : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    [Theory]
    [InlineData("/api/v1/calendar/feed/Al5EiF2sLjqerS5hHkJIUx78igE25gWgP3FJF8Dd.ics", "/api/v1/calendar/feed/***")]
    [InlineData("/api/v1/files/0f3a9c2b7d4e4c1a9b8e7d6c5b4a3f2e", "/api/v1/files/***")]
    [InlineData("/api/v1/confidential/AbCdEfGhIjKlMnOpQrStUvWxYz012345/open", "/api/v1/confidential/***/open")]
    [InlineData("/api/v1/mail/p/eyJLaW5kIjoyLCJUZW5hbnRJZCI6IjAx.sig", "/api/v1/mail/p/***")]
    [InlineData("/API/V1/MAIL/IMG/eyJLaW5kIjoxLCJU", "/API/V1/MAIL/IMG/***")]
    [InlineData("/api/v1/exports/d/k7Hq2sPz9Lw", "/api/v1/exports/d/***")]
    public void Link_tokens_never_reach_the_logs(string path, string logged)
    {
        var sink = new Collect();
        using (var log = new LoggerConfiguration().Enrich.FromLogContext().Enrich.With(new LinkTokenRedactor()).WriteTo.Sink(sink).CreateLogger())
        {
            // As ASP.NET does: the path is a scope property on every event of the request, and the summary line names it too.
            using (LogContext.PushProperty("RequestPath", path))
            {
                log.Warning("Something went wrong");
            }

            log.Information("HTTP {RequestMethod} {RequestPath} responded {StatusCode}", "GET", path, 200);
        }

        sink.Events.Should().HaveCount(2);
        sink.Events.Should().OnlyContain(e => ((ScalarValue)e.Properties["RequestPath"]).Value as string == logged);
        sink.Events[1].RenderMessage().Should().Be($"HTTP \"GET\" \"{logged}\" responded 200");
    }

    [Theory]
    [InlineData("/api/v1/mail/conversations")]
    [InlineData("/api/v1/calendar/feed")]
    [InlineData("/api/v1/files")]
    [InlineData("/api/v1/mail/threads/0f3a9c2b-7d4e-4c1a-9b8e-7d6c5b4a3f2e")]
    public void Other_paths_are_logged_as_they_are(string path) => LinkTokenRedactor.Redact(path).Should().BeNull();
}
