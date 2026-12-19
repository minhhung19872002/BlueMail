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

    [Fact]
    public void Our_production_containers_keep_no_capability_and_gain_no_privilege()
    {
        // Running as a user (BUG-253) still left Docker's default capabilities in the bounding set and setuid programs of the base
        // image usable: each BlueMail service drops every capability and sets no-new-privileges (BUG-261).
        var compose = File.ReadAllText(Path.Combine(Repo.Root, "deploy", "docker-compose.yml")).Replace("\r\n", "\n", StringComparison.Ordinal);
        compose.Should().Contain("x-hardened: &hardened\n  cap_drop: [ALL]\n  security_opt: [\"no-new-privileges:true\"]\n");
        var services = System.Text.RegularExpressions.Regex.Split(compose[compose.IndexOf("\nservices:\n", StringComparison.Ordinal)..], "\n  (?=[a-z])").Skip(1)
            .Where(s => s.Contains("image: bluemail/", StringComparison.Ordinal)).ToList();
        services.Select(s => s[..s.IndexOf(':', StringComparison.Ordinal)]).Should().BeEquivalentTo(["api", "worker", "mx", "submission", "imap", "outbound", "web"]);
        foreach (var s in services)
        {
            s.Should().Contain("<<: [*logging, *hardened]", "{0} must be hardened", s[..s.IndexOf(':', StringComparison.Ordinal)]);
        }

        // The web image's caddy came with a file capability: without capabilities exec failed and the site was down (BUG-261).
        File.ReadAllText(Path.Combine(Repo.Root, "deploy", "docker", "web.Dockerfile")).Should().Contain("cp /usr/bin/caddy /tmp/caddy && mv /tmp/caddy /usr/bin/caddy");
    }

    [Fact]
    public void Production_valkey_needs_a_password()
    {
        // Valkey holds the revoked-session and app-password marks and the sign-in failure counters: without a password any
        // container of the stack (the web server too) could clear them (BUG-255).
        var compose = File.ReadAllText(Path.Combine(Repo.Root, "deploy", "docker-compose.yml"));
        compose.Should().Contain("\"--requirepass\", \"${BM_VALKEY_PASSWORD:?");
        // Full memory evicts the keys nearest their end first (15-minute counters), not the least read: a revoked-session mark is
        // read only when that session comes back, so under LRU a flood of new keys pushed it out first (BUG-256).
        compose.Should().Contain("\"--maxmemory-policy\", \"volatile-ttl\"");
        compose.Should().Contain("BM_VALKEY: \"valkey:6379,password=${BM_VALKEY_PASSWORD:?");
        // An overlay that sets Valkey's command again must keep the password (the VM's does).
        foreach (var overlay in Directory.EnumerateFiles(Path.Combine(Repo.Root, "deploy"), "docker-compose.*.yml", SearchOption.AllDirectories)
                     .Where(f => !f.EndsWith("docker-compose.dev.yml", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(overlay);
            if (text.Contains("\"valkey-server\"", StringComparison.Ordinal))
            {
                text.Should().Contain("\"--requirepass\", \"${BM_VALKEY_PASSWORD:?", "{0} drops the password", Path.GetFileName(overlay));
                text.Should().Contain("\"--maxmemory-policy\", \"volatile-ttl\"", "{0}: revoked-session marks must outlive short counters (BUG-256)", Path.GetFileName(overlay));
            }
        }

        File.ReadAllText(Path.Combine(Repo.Root, "scripts", "install.sh")).Should().Contain("BM_VALKEY_PASSWORD=$(rand_hex");
        File.ReadAllText(Path.Combine(Repo.Root, "deploy", ".env.example")).Should().Contain("BM_VALKEY_PASSWORD=");
    }

    [Fact]
    public void The_vm_web_server_sits_only_on_the_edge_network()
    {
        // The SPA's static server needs nobody but the shared proxy: on the default network a flaw in it reached Postgres,
        // Valkey and S3 (BUG-257). Its service block in the VM overlay names the edge network alone.
        var lines = File.ReadAllLines(Path.Combine(Repo.Root, "deploy", "vm", "docker-compose.vm.yml"));
        var start = Array.FindIndex(lines, l => l == "  web:");
        start.Should().BeGreaterThan(0);
        var block = lines.Skip(start + 1).TakeWhile(l => l.Length == 0 || l.StartsWith("    ", StringComparison.Ordinal)).ToList();
        block.Select(l => l.Split('#')[0].Trim()).Should().Contain("networks: !override [edge]");
    }
}
