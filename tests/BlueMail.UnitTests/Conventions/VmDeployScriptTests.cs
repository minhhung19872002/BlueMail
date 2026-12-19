using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BlueMail.UnitTests.Conventions;

/// <summary>deploy/vm/bluemail.sh run by sh with a docker that only answers what the test says (BUG-268).</summary>
public class VmDeployScriptTests
{
    private static (int Code, string Env, string Output) Up(string version, string states)
    {
        var dir = Path.Combine(Path.GetTempPath(), "bm-vmscript-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "deploy"));
        Directory.CreateDirectory(Path.Combine(dir, "bin"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "deploy", ".env"), "BM_IMAGE_REPO=ghcr.io/x\nBM_VERSION=1111111\n");
            File.WriteAllText(Path.Combine(dir, "states.txt"), states);
            // "compose ps" prints the states; everything else (pull, up, exec of the API's health check) succeeds.
            File.WriteAllText(Path.Combine(dir, "bin", "docker"),
                "#!/bin/sh\ncase \"$*\" in\n  *\" ps -a \"*) cat \"$BM_TEST_STATES\" ;;\n  *) exit 0 ;;\nesac\n");
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                File.SetUnixFileMode(Path.Combine(dir, "bin", "docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var psi = new ProcessStartInfo("sh", [Path.Combine(Repo.Root, "deploy", "vm", "bluemail.sh"), "up", version])
            {
                WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            var sep = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ";" : ":";
            psi.Environment["PATH"] = Path.Combine(dir, "bin") + sep + Environment.GetEnvironmentVariable("PATH");
            psi.Environment["BM_TEST_STATES"] = Path.Combine(dir, "states.txt").Replace('\\', '/');
            psi.Environment["BM_HEALTH_TRIES"] = "1";
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            p.WaitForExit(60_000).Should().BeTrue();
            return (p.ExitCode, File.ReadAllText(Path.Combine(dir, "deploy", ".env")), output.Result + error.Result);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Up_waits_for_every_service_and_goes_back_when_one_is_not_running()
    {
        const string ok = "api running healthy\nweb running \nvalkey running \n";
        var (code, env, output) = Up("2222222", ok);
        code.Should().Be(0, output);
        env.Should().Contain("BM_VERSION=2222222");

        // The API healthy, the web server restarting in a loop: not up (the site answered 502 while the script said "up").
        (code, env, output) = Up("2222222", "api running healthy\nweb restarting \n");
        code.Should().Be(1, output);
        env.Should().Contain("BM_VERSION=1111111", "the previous version comes back");
        (code, _, output) = Up("2222222", "api running healthy\nmx running unhealthy\n");
        code.Should().Be(1, output);
    }

    [Theory]
    [InlineData("x/;e touch pwned")]
    [InlineData("abc")]
    [InlineData("1234567890abcdef1234567890abcdef1234567890")]
    [InlineData("ABCDEF1")]
    public void Up_takes_only_a_commit_id(string version)
    {
        var (code, env, output) = Up(version, "api running healthy\n");
        code.Should().Be(2, output);
        env.Should().Contain("BM_VERSION=1111111");
    }
}
