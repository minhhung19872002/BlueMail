using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;
using BlueMail.Application.Scanning;
using BlueMail.Infrastructure.Health;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace BlueMail.UnitTests.Security;

/// <summary>
/// An exception that leaves a BackgroundService stops its whole process, and with it every connection. A timeout is a plain
/// failure to try again later, but comes as TimeoutException (Valkey) or OperationCanceledException (HttpClient, S3) - the types
/// that filters written for other things let through.
/// </summary>
public class TimeoutsDoNotStopServicesTests
{
    /// <summary>Answers every call of an interface with <see cref="Answer"/>.</summary>
    public class Fake : DispatchProxy
    {
        public Func<MethodInfo, object?> Answer { get; set; } = _ => null;

        public static T Of<T>(Func<MethodInfo, object?> answer) where T : class
        {
            var p = Create<T, Fake>();
            ((Fake)(object)p).Answer = answer;
            return p;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Answer(targetMethod!);
    }

    private static async Task RunsOnAsync(BackgroundService service, Func<int> calls)
    {
        await service.StartAsync(default);
        for (var i = 0; i < 100 && calls() == 0; i++)
        {
            await Task.Delay(20);
        }

        await Task.Delay(200);
        calls().Should().BePositive();
        service.ExecuteTask!.IsCompleted.Should().BeFalse("the service waits for its next round: " + service.ExecuteTask.Exception?.Message);
        await service.StopAsync(default);
    }

    [Fact]
    public async Task A_heartbeat_valkey_is_too_slow_for_is_only_missed()
    {
        var calls = 0;
        var db = Fake.Of<IDatabase>(_ =>
        {
            Interlocked.Increment(ref calls);
            throw new RedisTimeoutException(CommandFlags.None, "Timeout awaiting response", CommandStatus.Sent);
        });
        var service = new ServiceHeartbeat("test", Fake.Of<IConnectionMultiplexer>(m => m.Name == nameof(IConnectionMultiplexer.GetDatabase) ? db : null),
            NullLogger<ServiceHeartbeat>.Instance);
        await RunsOnAsync(service, () => calls);
    }

    private sealed class Stalled : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout", new TimeoutException());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_public_suffix_download_that_times_out_keeps_the_current_list(bool storeTimesOutToo)
    {
        var s3 = Fake.Of<IAmazonS3>(_ => Task.FromException<GetObjectResponse>(storeTimesOutToo
            ? new TaskCanceledException("S3 timed out", new TimeoutException())
            : new AmazonS3Exception("none") { StatusCode = System.Net.HttpStatusCode.NotFound }));
        using var handler = new Stalled();
        await RunsOnAsync(new PublicSuffixFeed(s3, new ConfigurationBuilder().Build(), NullLogger<PublicSuffixFeed>.Instance) { Handler = handler }, () => handler.Calls);
    }

    [Fact]
    public void Filters_for_cancellation_ask_whether_the_work_was_really_cancelled()
    {
        var src = Path.GetFullPath(Path.Combine(Here(), "..", "..", "..", "src"));
        var bad = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: Path.GetFileName(f), Line: i + 1, Text: line)))
            .Where(l => Regex.IsMatch(l.Text, @"when \(\w+ is not OperationCanceledException\)"))
            .Select(l => $"{l.File}:{l.Line}").ToList();
        bad.Should().BeEmpty("a timeout is an OperationCanceledException too: add \"|| !ct.IsCancellationRequested\"");
    }

    private static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
