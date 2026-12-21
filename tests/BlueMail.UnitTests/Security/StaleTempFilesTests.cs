using BlueMail.Infrastructure.Storage;
using FluentAssertions;
using Xunit;

namespace BlueMail.UnitTests.Security;

public sealed class StaleTempFilesTests
{
    /// <summary>BUG-406: plaintext temp files a crashed run left behind are removed at start; files being written and other programs' files stay.</summary>
    [Fact]
    public void Old_temp_files_of_ours_are_removed_and_nothing_else()
    {
        var dir = Directory.CreateTempSubdirectory("stale-test-").FullName;
        try
        {
            var now = DateTime.UtcNow;
            string Make(string name, TimeSpan age)
            {
                var path = Path.Combine(dir, name);
                File.WriteAllText(path, "x");
                File.SetLastWriteTimeUtc(path, now - age);
                return path;
            }

            var leftover = Make("bm-export-0123.zip", TimeSpan.FromDays(2));
            var leftover2 = Make("bm-tmp-abcd", TimeSpan.FromHours(7));
            var current = Make("bm-upload-ffff", TimeSpan.FromMinutes(5));
            var foreign = Make("other-program.tmp", TimeSpan.FromDays(9));

            StaleTempFiles.Sweep(dir, now - StaleTempFiles.Age).Should().Be(2);

            File.Exists(leftover).Should().BeFalse();
            File.Exists(leftover2).Should().BeFalse();
            File.Exists(current).Should().BeTrue("a file still being written is kept");
            File.Exists(foreign).Should().BeTrue("only our own files are touched");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_missing_directory_is_not_an_error() =>
        StaleTempFiles.Sweep(Path.Combine(Path.GetTempPath(), "bm-none-" + Guid.NewGuid().ToString("N")), DateTime.UtcNow).Should().Be(0);
}
