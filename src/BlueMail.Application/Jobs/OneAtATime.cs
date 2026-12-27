using System.Diagnostics;
using System.Reflection;
using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Npgsql;

namespace BlueMail.Application.Jobs;

/// <summary>
/// One run of this job at a time, over every worker process. In place of Hangfire's <c>DisableConcurrentExecution</c>, whose lock is a row
/// anyone takes away once it is <c>DistributedLockTimeout</c> old, also while its holder still runs: a job of more than ten minutes ran
/// twice side by side, and its end then took away the lock of the other run (BUG-1038).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OneAtATimeAttribute : Attribute
{
    /// <summary>
    /// How long a run waits for its turn before it fails (and is tried again). 0, for a job that comes again by itself: it leaves
    /// this round to the one that runs, instead of keeping a worker waiting.
    /// </summary>
    public int WaitSeconds { get; init; }
}

/// <summary>
/// Holds a PostgreSQL advisory lock on a connection of its own while the job runs: it lasts as long as the job does, and PostgreSQL gives it
/// back when the process or its connection dies.
/// </summary>
internal sealed class OneAtATimeFilter(string connectionString) : IServerFilter, IJobFilterProvider
{
    private const string Turn = "bm:turn";

    private readonly string _connection = new NpgsqlConnectionStringBuilder(connectionString)
    {
        Pooling = false, KeepAlive = 60, ApplicationName = "bluemail-job-turn",
    }.ConnectionString;

    public IEnumerable<JobFilter> GetFilters(Job job) =>
        job?.Method.GetCustomAttribute<OneAtATimeAttribute>() is null ? [] : [new JobFilter(this, JobFilterScope.Method, null)];

    public void OnPerforming(PerformingContext context)
    {
        var method = context.BackgroundJob.Job.Method;
        var wait = TimeSpan.FromSeconds(method.GetCustomAttribute<OneAtATimeAttribute>()!.WaitSeconds);
        var c = new NpgsqlConnection(_connection);
        try
        {
            c.Open();
            using var take = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended(@key, 0))", c);
            take.Parameters.AddWithValue("key", "bm:job:" + method.DeclaringType!.Name + "." + method.Name);
            var since = Stopwatch.StartNew();
            while (!(bool)take.ExecuteScalar()!)
            {
                if (wait == TimeSpan.Zero)
                {
                    context.Canceled = true;
                    c.Dispose();
                    return;
                }

                if (since.Elapsed >= wait)
                {
                    throw new TimeoutException($"{method.Name} still runs after {wait.TotalSeconds:0} s");
                }

                context.CancellationToken.ShutdownToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
                context.CancellationToken.ThrowIfCancellationRequested();
            }

            context.Items[Turn] = c;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    public void OnPerformed(PerformedContext context)
    {
        if (context.Items.Remove(Turn, out var c))
        {
            ((NpgsqlConnection)c).Dispose();
        }
    }
}
