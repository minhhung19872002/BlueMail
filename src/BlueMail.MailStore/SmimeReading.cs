namespace BlueMail.MailStore;

/// <summary>
/// Opens the S/MIME layers of a stored message for the reader (docs/00 D44): decrypts with the reader's keys, verifies signatures.
/// Implemented in the application layer (keys, trust policy, revocation fetching); the store only asks. Null: nothing to do
/// (S/MIME turned off by policy).
/// </summary>
public interface ISmimeOpener
{
    /// <param name="raw">The whole stored message.</param>
    /// <param name="from">The sender's address (the signer must be them).</param>
    /// <param name="verify">False when only the content is needed (an attachment), not the signature status.</param>
    Task<SmimeOutcome?> OpenAsync(MailboxAccess access, byte[] raw, string? from, bool verify, CancellationToken ct);
}

/// <summary>
/// Inner: the opened entity to show instead of the stored one (opaque signed or encrypted mail); null: show the stored one.
/// ClearSigned: the bytes the signature of a clear-signed message covers.
/// </summary>
public sealed record SmimeOutcome(byte[]? Inner, SmimeSummary Summary, ReadOnlyMemory<byte>? ClearSigned = null);

/// <summary>
/// What the reader is told (Outlook's signature and encryption banners). Status: the SmimeSignatureStatus name of the first
/// signature, null when not signed. Error: no_key, malformed_smime, … when a layer could not be opened.
/// </summary>
public sealed record SmimeSummary(
    bool IsSigned,
    bool IsEncrypted,
    string? Status,
    string? Detail,
    IReadOnlyList<string> SignerAddresses,
    string? SignerSubject,
    string? SignerIssuer,
    DateTimeOffset? SignedAt,
    DateTimeOffset? CertificateNotAfter,
    string? Error)
{
    /// <summary>Decrypted without authentication: remote images are never loaded (they could carry the text away, BUG-429).</summary>
    public bool MayBeAltered { get; init; }
}

public sealed partial class PgMailStore
{
    /// <summary>Whether the top of a message is an S/MIME layer: clear-signed, or opaque signed/encrypted.</summary>
    internal static bool IsSmime(BlueMail.Mime.MimeEntity root, out bool opaque)
    {
        var type = root.MediaType.ToLowerInvariant();
        opaque = type is "application/pkcs7-mime" or "application/x-pkcs7-mime"
                 || (type == "application/octet-stream" && root.FileName?.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase) == true);
        return opaque || (type == "multipart/signed"
                          && root.ContentType["protocol"]?.ToLowerInvariant() is "application/pkcs7-signature" or "application/x-pkcs7-signature");
    }

    /// <summary>
    /// Whether all the reader shows of a clear-signed message is what its signature covers. The signature is checked over bytes found
    /// by one parser and the message is shown from the tree of another: where they disagree, or a part stands beside the two, a good
    /// signature would vouch for content nobody signed (BUG-425).
    /// </summary>
    internal static bool ShowsOnlySigned(BlueMail.Mime.MimeEntity root, ReadOnlySpan<byte> raw, ReadOnlyMemory<byte>? signed)
    {
        if (signed is not { } covered || root.Children.Count != 2 || !root.Children[1].IsLeaf
            || root.Children[1].MediaType.ToLowerInvariant() is not ("application/pkcs7-signature" or "application/x-pkcs7-signature"))
        {
            return false;
        }

        var start = root.Children[0].HeaderOffset;
        var end = start + covered.Length;
        return end <= raw.Length && raw[(int)start..(int)end].SequenceEqual(covered.Span)
               // A tree may count the line break before the delimiter as the part's.
               && root.Children[0].Walk().All(e => e.HeaderOffset >= start && e.BodyEndOffset <= end + 2);
    }

    /// <summary>
    /// The message as the reader sees it: for opaque S/MIME the opened inner entity replaces the stored one (its part paths are
    /// the inner ones), for clear-signed mail the stored tree stays and only the summary is added.
    /// </summary>
    private async Task<(Domain.Mail.Message Row, Stream Raw, BlueMail.Mime.MimeMessage Parsed, SmimeSummary? Smime, bool Inner)?> LoadViewAsync(
        MailboxAccess access, Guid messageId, bool verify, CancellationToken ct)
    {
        var loaded = await LoadAsync(access, messageId, ct);
        if (loaded is null)
        {
            return null;
        }

        var (row, raw, parsed) = loaded.Value;
        var opener = smimeOpeners.FirstOrDefault();
        if (opener is null || !IsSmime(parsed.Root, out var opaque) || (!opaque && !verify))
        {
            return (row, raw, parsed, null, false);
        }

        var bytes = new byte[raw.Length];
        raw.Position = 0;
        await raw.ReadExactlyAsync(bytes, ct);
        var outcome = await opener.OpenAsync(access, bytes, row.FromAddr, verify, ct);
        if (outcome is null)
        {
            return (row, raw, parsed, null, false);
        }

        if (!opaque || outcome.Inner is null)
        {
            raw.Position = 0;
            var summary = outcome.Summary;
            if (!opaque && summary.IsSigned && !ShowsOnlySigned(parsed.Root, bytes, outcome.ClearSigned))
            {
                summary = summary with { Status = "Invalid", Detail = "content_outside_signature" };
            }

            return (row, raw, parsed, summary, false);
        }

        await raw.DisposeAsync();
        var inner = new MemoryStream(outcome.Inner, writable: false);
        var innerParsed = BlueMail.Mime.MimeMessage.Parse(inner);
        return (row, inner, innerParsed, outcome.Summary, true);
    }
}
