namespace BlueMail.Scanner;

/// <summary>
/// Temporary files that hold what is being scanned (attachments in plain text). They go when closed; a process that is killed leaves
/// them, and the sweep at start removes only files named "bm-*": under the system's own names they stayed on the disk (BUG-527).
/// </summary>
public static class SpoolFile
{
    public const string Prefix = "bm-scan-";

    public static FileStream Create(bool asynchronous = false)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = 81920,
            Options = FileOptions.DeleteOnClose | (asynchronous ? FileOptions.Asynchronous : FileOptions.None),
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(Path.Combine(Path.GetTempPath(), Prefix + Guid.NewGuid().ToString("N")), options);
    }
}
