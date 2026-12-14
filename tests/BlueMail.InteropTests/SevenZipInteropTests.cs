using BlueMail.Scanner;

namespace BlueMail.InteropTests;

/// <summary>
/// 7z directories as 7-Zip itself writes them (7zz in the tools container): the LZMA-compressed directory (the default),
/// LZMA and LZMA2 coders, an uncompressed directory, a large one, and an encrypted one (-mhe, which stays unlistable).
/// The scanner lists the names and stops a program packed inside.
/// </summary>
public sealed class SevenZipInteropTests
{
    private const string Dir = "tests/interop/out/7z";
    private static readonly string HostDir = Path.Combine(ToolsContainer.RepoRoot, "tests", "interop", "out", "7z");
    private static readonly IFileScanner Scanner = BlueMailScanners.Create();

    private static void Sh(string script)
    {
        var (code, stdout, stderr) = ToolsContainer.Exec("sh", "-c", script);
        code.Should().Be(0, $"{script}\n{stdout}\n{stderr}");
    }

    [Fact]
    public async Task The_scanner_lists_what_7zip_packs_and_stops_a_program_inside()
    {
        Directory.CreateDirectory(HostDir);
        foreach (var f in Directory.GetFiles(HostDir))
        {
            File.Delete(f);
        }

        // The files are made in the container (a program name with text inside; nothing an antivirus looks at).
        var src = "/tmp/7zsrc";
        var o = ToolsContainer.InContainer(Dir);
        Sh($"rm -rf {src} && mkdir -p '{src}/Hồ sơ' {src}/many && printf 'notes' > {src}/notes.txt && printf 'not a program' > '{src}/Hồ sơ/setup.exe'"
           + $" && for i in $(seq 1 400); do printf \"$i\" > {src}/many/file-$i.txt; done"
           + $" && cd {src} && 7zz a -bd -t7z {o}/default.7z notes.txt 'Hồ sơ' >/dev/null"
           + $" && 7zz a -bd -t7z -m0=lzma {o}/lzma.7z notes.txt 'Hồ sơ' >/dev/null"
           + $" && 7zz a -bd -t7z -mhc=off {o}/plain-header.7z notes.txt 'Hồ sơ' >/dev/null"
           + $" && 7zz a -bd -t7z {o}/many.7z many notes.txt >/dev/null"
           + $" && 7zz a -bd -t7z -mhe=on -pS3cret {o}/encrypted.7z notes.txt 'Hồ sơ' >/dev/null"
           + $" && 7zz a -bd -t7z {o}/clean.7z notes.txt many >/dev/null");

        foreach (var name in new[] { "default", "lzma", "plain-header" })
        {
            await using var s = File.OpenRead(Path.Combine(HostDir, name + ".7z"));
            ArchiveListing.SevenZip(s, out var entries).Should().BeTrue(name);
            entries.Select(e => e.Name).Should().Contain("notes.txt").And.Contain("Hồ sơ/setup.exe", name);

            s.Position = 0;
            var r = await Scanner.ScanAsync(s, name + ".7z");
            r.Status.Should().Be(ScanStatus.Malicious, name + ": " + string.Join("; ", r.Findings));
            r.Findings.Should().Contain(f => f.Code == ScanCodes.BlockedType, name);
        }

        await using (var s = File.OpenRead(Path.Combine(HostDir, "many.7z")))
        {
            ArchiveListing.SevenZip(s, out var entries).Should().BeTrue();
            entries.Select(e => e.Name).Should().Contain("many/file-400.txt").And.HaveCount(402, "400 files, their folder and notes.txt");
        }

        await using (var s = File.OpenRead(Path.Combine(HostDir, "clean.7z")))
        {
            (await Scanner.ScanAsync(s, "clean.7z")).Status.Should().Be(ScanStatus.Clean, "a listable archive of text files is clean");
        }

        await using (var s = File.OpenRead(Path.Combine(HostDir, "encrypted.7z")))
        {
            ArchiveListing.SevenZip(s, out _).Should().BeFalse("an encrypted directory cannot be read without the password");
            s.Position = 0;
            (await Scanner.ScanAsync(s, "encrypted.7z")).Findings.Should().Contain(f => f.Code == ScanCodes.ArchiveUnlistable);
        }
    }
}
