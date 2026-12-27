using System.Reflection;
using BlueMail.Application.Jobs;
using BlueMail.IntegrationTests.Infrastructure;
using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>One run of a periodic job at a time, however long it takes (BUG-1038).</summary>
[Collection(StackCollection.Name)]
public sealed class PeriodicJobTurnTests(StackFixture stack)
{
    /// <summary>Jobs that run until told to stop.</summary>
    public static class Probe
    {
        public static readonly SemaphoreSlim Started = new(0);
        public static readonly SemaphoreSlim End = new(0);
        private static int _runs;

        public static int Runs => _runs;

        [OneAtATime]
        public static void Comes_again() => Run();

        [OneAtATime(WaitSeconds = 30)]
        public static void Must_run() => Run();

        [OneAtATime(WaitSeconds = 1)]
        public static void Waits_a_second() => Run();

        private static void Run()
        {
            Interlocked.Increment(ref _runs);
            Started.Release();
            End.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        }
    }

    private Task Perform(string method) => Task.Run(() =>
    {
        // As the server of another process does it: a filter of its own.
        var storage = stack.Api.Services.GetRequiredService<JobStorage>();
        var performer = new BackgroundJobPerformer(new JobFilterProviderCollection(new OneAtATimeFilter(stack.ConnectionString)));
        using var connection = storage.GetConnection();
        var job = new Job(typeof(Probe), typeof(Probe).GetMethod(method)!);
        performer.Perform(new PerformContext(storage, connection, new BackgroundJob(Guid.NewGuid().ToString("N"), job, DateTime.UtcNow), new JobCancellationToken(false)));
    });

    [Fact]
    public async Task A_round_that_still_runs_is_not_joined_by_the_next_and_what_must_run_waits_for_its_turn()
    {
        var first = Perform(nameof(Probe.Comes_again));
        (await Probe.Started.WaitAsync(TimeSpan.FromSeconds(20))).Should().BeTrue();
        await Perform(nameof(Probe.Comes_again));
        Probe.Runs.Should().Be(1, "the next round leaves it to the one that runs");
        Probe.End.Release();
        await first;
        Probe.End.Release();
        await Perform(nameof(Probe.Comes_again));
        Probe.Runs.Should().Be(2, "and its turn comes back at the end");

        await Probe.Started.WaitAsync();
        var one = Perform(nameof(Probe.Must_run));
        await Probe.Started.WaitAsync(TimeSpan.FromSeconds(20));
        var two = Perform(nameof(Probe.Must_run));
        await Task.Delay(2500);
        Probe.Runs.Should().Be(3);
        Probe.End.Release(2);
        await Task.WhenAll(one, two);
        Probe.Runs.Should().Be(4, "work somebody asked for is not lost");
        await Probe.Started.WaitAsync();

        one = Perform(nameof(Probe.Waits_a_second));
        await Probe.Started.WaitAsync(TimeSpan.FromSeconds(20));
        await FluentActions.Awaiting(() => Perform(nameof(Probe.Waits_a_second))).Should().ThrowAsync<Exception>("Hangfire tries it again later");
        Probe.End.Release();
        await one;
    }

    [Fact]
    public void Every_periodic_job_takes_turns() =>
        typeof(PeriodicJobs).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetParameters() is [{ ParameterType: var only }] && only == typeof(CancellationToken))
            .Where(m => m.GetCustomAttribute<OneAtATimeAttribute>() is null).Select(m => m.Name).Should().BeEmpty();
}
