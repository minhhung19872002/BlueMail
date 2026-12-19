namespace BlueMail.UnitTests.Conventions;

public class DeployImageTests
{
    [Fact]
    public void Every_production_image_runs_as_a_user_without_root()
    {
        // The web image (the SPA's Caddy, reached from the internet through the edge proxy) ran as root (BUG-253): a flaw in it
        // would own the container. Each production Dockerfile's last stage names a USER that is not root.
        var files = Directory.EnumerateFiles(Path.Combine(Repo.Root, "deploy", "docker"), "*.Dockerfile").ToList();
        files.Should().NotBeEmpty();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file).Select(l => l.Trim()).ToList();
            var lastStage = lines.FindLastIndex(l => l.StartsWith("FROM ", StringComparison.OrdinalIgnoreCase));
            var user = lines.Skip(lastStage).LastOrDefault(l => l.StartsWith("USER ", StringComparison.OrdinalIgnoreCase));
            user.Should().NotBeNull("{0} must switch to a user", Path.GetFileName(file));
            new[] { "root", "0" }.Should().NotContain(user![5..].Trim().Split(':')[0], "{0} runs as root", Path.GetFileName(file));
        }
    }
}
