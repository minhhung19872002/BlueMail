using BlueMail.Domain.Mail;
using BlueMail.Mime;
using BlueMail.Scanner;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.Application.Scanning;

/// <summary>What scanning a whole message found: each scanned part's status, and the first malicious finding.</summary>
public sealed record MessageScanResult(IReadOnlyDictionary<string, VirusStatus> Statuses, ScanFinding? Malicious);

/// <summary>
/// Scans the parts of a message the way the MX does: every leaf that is a file (attachment, named part, or a body that is not
/// text). Used where mail enters without the MX: SMTP submission (BUG-264) and IMAP APPEND (BUG-266).
/// </summary>
public static class MessageScan
{
    public static async Task<MessageScanResult> ScanAsync(IFileScanner scanner, MimeMessage parsed, byte[] raw, CancellationToken ct)
    {
        var statuses = new Dictionary<string, VirusStatus>(StringComparer.Ordinal);
        foreach (var part in parsed.Root.Walk().Where(p => p.IsLeaf && (p.IsAttachment || p.FileName is not null || !p.MediaType.StartsWith("text/", StringComparison.Ordinal))))
        {
            await using var body = part.OpenDecodedBody(new MemoryStream(raw, writable: false));
            var result = await scanner.ScanAsync(body, part.FileName, ct);
            statuses[part.PartPath] = result.Status switch
            {
                ScanStatus.Malicious => VirusStatus.Infected,
                ScanStatus.Suspicious => VirusStatus.Suspicious,
                _ => VirusStatus.Clean,
            };
            if (result.Status == ScanStatus.Malicious)
            {
                return new MessageScanResult(statuses, result.Findings.FirstOrDefault(f => f.Severity == ScanStatus.Malicious)
                                                       ?? new ScanFinding("malicious", ScanStatus.Malicious, part.FileName ?? "", ""));
            }
        }

        return new MessageScanResult(statuses, null);
    }

    /// <summary>
    /// The statuses for a copy delivered here without the MX (a forward, released quarantine), or null in a process with no
    /// scanner (its files are then UNSCANNED, as before).
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, VirusStatus>?> StatusesAsync(IServiceProvider services, byte[] raw, CancellationToken ct) =>
        services.GetService<IFileScanner>() is { } scanner ? (await ScanAsync(scanner, MimeMessage.Parse(raw), raw, ct)).Statuses : null;

    /// <summary>The scanner of a process that takes mail in: all layers, with the hash list and rule files kept current.</summary>
    public static IServiceCollection AddBlueMailScanner(this IServiceCollection services)
    {
        services.AddSingleton<MalwareHashList>();
        services.AddSingleton<PatternRuleScanner>();
        services.AddHostedService<ScannerFeeds>();
        services.AddSingleton<IFileScanner>(sp => new BudgetedScanner(BlueMailScanners.Create(sp.GetRequiredService<MalwareHashList>(), sp.GetRequiredService<PatternRuleScanner>())));
        return services;
    }
}
