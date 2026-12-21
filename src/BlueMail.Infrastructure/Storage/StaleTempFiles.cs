using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BlueMail.Infrastructure.Storage;

/// <summary>
/// Our temporary files ("bm-*" in the temp directory) hold plaintext mail, uploads and whole-tenant exports. They are deleted on
/// close or in a finally block, which a crash or an out-of-memory kill skips, and a restarted container keeps its disk (BUG-406).
/// At start, files of ours that nobody wrote to for a while are removed: a process sharing the directory (dev machine) keeps
/// what it is still writing.
/// </summary>
public sealed class StaleTempFiles(ILogger<StaleTempFiles> log) : IHostedService
{
    public const string Prefix = "bm-";
    public static readonly TimeSpan Age = TimeSpan.FromHours(6);

    /// <summary>Deletes files named <see cref="Prefix"/>* in <paramref name="directory"/> last written before <paramref name="before"/>.</summary>
    public static int Sweep(string directory, DateTime before)
    {
        var removed = 0;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, Prefix + "*", SearchOption.TopDirectoryOnly);
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }

        foreach (var file in files)
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < before)
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch (IOException)
            {
                // In use (Windows) or gone meanwhile.
            }
            catch (UnauthorizedAccessException)
            {
                // Not ours to delete.
            }
        }

        return removed;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var removed = Sweep(Path.GetTempPath(), DateTime.UtcNow - Age);
        if (removed > 0)
        {
            log.LogWarning("Removed {Count} temporary files left by an earlier run", removed);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
