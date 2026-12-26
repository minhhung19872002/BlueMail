using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using BlueMail.Application.Features.MailAccess;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.MailStore;
using BlueMail.Mime;
using BlueMail.Protocols.Imap;
using BlueMail.Protocols.Smtp;

namespace BlueMail.Imap;

public sealed record ImapServerOptions
{
    public required string Hostname { get; init; }
    public long MaxAppendBytes { get; init; } = 50L * 1024 * 1024;
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan AuthTimeout { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>The longest a client may go without accepting the next part of a response (BUG-278).</summary>
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromMinutes(2);
    public int MaxBadCommands { get; init; } = 20;

    /// <summary>Signed-in connections one account may hold in this process (Gmail allows 15; BUG-313).</summary>
    public int MaxConnectionsPerUser { get; init; } = 30;

    /// <summary>Messages selected folders may hold in memory at once (BUG-308).</summary>
    public SelectedRows SelectedRows { get; init; } = SelectedRows.Default;

    /// <summary>
    /// Protocol trace (BM_IMAP_TRACE=1): logs every command (credentials of LOGIN/AUTHENTICATE replaced) and every
    /// BAD/NO answer, to diagnose a mail program. Off in normal operation: it shows what users do.
    /// </summary>
    public bool Trace { get; init; }
}

/// <summary>An IMAP folder: a label of the mailbox (Gmail-like: one message can be in many folders).</summary>
internal sealed record Folder(Guid LabelId, string? SystemKey, string Name, string? SpecialUse, bool Subscribed, bool HasChildren)
{
    public string Wire => ModifiedUtf7.Encode(Name);
    public bool IsTrashOrSpam => SystemKey is SystemLabels.Trash or SystemLabels.Spam;
}

internal sealed class Selected(Folder folder, bool readOnly)
{
    public Folder Folder { get; } = folder;
    public bool ReadOnly { get; } = readOnly;
    public List<ImapMessageRow> Rows { get; set; } = [];
    public long Modseq { get; set; }
    public long UidValidity { get; set; }
    public long UidNext { get; set; }

    /// <summary>An expunge is held back (RFC 3501 7.4.1) and this QRESYNC client was told the mod-sequence before it.</summary>
    public bool ExpungeHeld { get; set; }

    /// <summary>\Recent for this session (RFC 3501 2.3.2): messages that arrived since another session last selected the folder.</summary>
    public HashSet<long> Recent { get; } = [];

    /// <summary>Keywords announced in FLAGS; a new one is announced before it is used (RFC 3501 7.2.6).</summary>
    public SortedSet<string> Keywords { get; } = new(StringComparer.Ordinal);
}

internal sealed class ImapBadException(string message) : Exception(message);

internal sealed class ImapNoException(string text, string? code = null) : Exception(text)
{
    public string? Code { get; } = code;
}

/// <summary>
/// One IMAP4rev1 connection (RFC 3501) with IDLE, UIDPLUS, MOVE, SPECIAL-USE, LIST-EXTENDED, CONDSTORE/QRESYNC,
/// LITERAL+, NAMESPACE, ID, ENABLE, UNSELECT, CHILDREN, COMPRESS=DEFLATE, SASL-IR. Labels are folders; mail changes go
/// through the mail store like every other client.
/// </summary>
internal sealed partial class ImapSession(
    Stream stream, bool implicitTls, IPAddress ip, IServiceProvider services, ImapServerOptions options, Func<System.Security.Cryptography.X509Certificates.X509Certificate2> certificate,
    MailLoginService logins, ImapSessionRegistry registry, ILogger log) : IDisposable
{
    private Stream _stream = stream;
    private ImapReader _reader = null!;
    private ImapResponseWriter _w = null!;
    private bool _tls = implicitTls;
    private MailLogin? _login;
    private MailboxAccess? _access;
    private Selected? _sel;
    private IDisposable? _selShare; // the selected folder's part of options.SelectedRows (BUG-308)

    /// <summary>UIDs of the result saved by SEARCH RETURN (SAVE), "$" in later commands (RFC 5182).</summary>
    private IReadOnlyList<long> _saved = [];
    private bool _condstore;

    /// <summary>
    /// A CONDSTORE enabling command (RFC 7162 3.1: FETCH/SEARCH with MODSEQ, CHANGEDSINCE, UNCHANGEDSINCE): from now on FETCH
    /// responses carry MODSEQ; the first one with a mailbox selected also reports its HIGHESTMODSEQ.
    /// </summary>
    private void EnableCondstore()
    {
        if (_condstore)
        {
            return;
        }

        _condstore = true;
        if (_sel is not null)
        {
            _w.Line($"* OK [HIGHESTMODSEQ {_sel.Modseq.ToString(System.Globalization.CultureInfo.InvariantCulture)}] Highest");
        }
    }
    private bool _qresync;
    private int _bad;
    private volatile bool _revoked;
    private readonly SemaphoreSlim _mailboxChanged = new(0);
    private readonly string _traceId = Guid.NewGuid().ToString("N")[..6];
    private string _endReason = "client closed the connection";

    /// <summary>Per folder, the highest UID some session has already seen (\Recent belongs to the first one, process-wide).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> RecentSeen = new();

    /// <summary>Makes sure the folder has a "seen up to" mark (before mail is added to it, so the new mail counts as recent).</summary>
    internal static void ObserveFolder(Guid label, long highestUid) => RecentSeen.TryAdd(label, highestUid);

    private string Capabilities()
    {
        var caps = new List<string> { "IMAP4rev1", "LITERAL+", "SASL-IR", "ID", "ENABLE", "IDLE", "NAMESPACE", "UNSELECT", "CHILDREN" };
        if (_login is null)
        {
            if (!_tls)
            {
                caps.Add("STARTTLS");
                caps.Add("LOGINDISABLED"); // RFC 3501 6.2.3 / RFC 8314: no passwords over plaintext
            }
            else
            {
                caps.AddRange(Sasl.Mechanisms.Select(m => "AUTH=" + m));
            }
        }
        else
        {
            caps.AddRange(["UIDPLUS", "MOVE", "SPECIAL-USE", "LIST-EXTENDED", "CONDSTORE", "QRESYNC", "ESEARCH", "SEARCHRES", "SORT", "SORT=DISPLAY", "ESORT", "THREAD=ORDEREDSUBJECT", "THREAD=REFERENCES", "MULTIAPPEND", "BINARY", "CATENATE", "CONTEXT=SEARCH", "CONTEXT=SORT", "PARTIAL", "UIDBATCHES", "NOTIFY", "URLAUTH", "URLAUTH=BINARY"]);
            if (!_w.Compressed)
            {
                caps.Add("COMPRESS=DEFLATE");
            }
        }

        return string.Join(' ', caps);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (_tls)
        {
            try
            {
                _stream = await TlsAsync(_stream, ct);
            }
            catch (Exception e) when (e is IOException or AuthenticationException or ObjectDisposedException or OperationCanceledException)
            {
                // Silent past the time limit, or gone during the handshake: the client left, not a server fault (BUG-238).
                log.LogDebug(e, "IMAP TLS handshake from {Ip} did not complete", ip);
                return;
            }
        }

        // Before sign-in a line carries a user name and a password at most, also inside AUTHENTICATE and IDLE, which read lines
        // without the per-literal check below (BUG-169).
        _reader = new ImapReader(_stream, new ImapReaderOptions { MaxLiteralLength = options.MaxAppendBytes, SpoolThreshold = 1024 * 1024 })
        {
            MaxLineLiteralBytes = PreLoginLineLiteralBytes,
        };
        _w = new ImapResponseWriter(_stream) { WriteTimeout = options.WriteTimeout };
        try
        {
            _w.Line("* OK [CAPABILITY " + Capabilities() + "] " + options.Hostname + " BlueMail IMAP ready");
            await _w.FlushAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                if (_revoked)
                {
                    _w.Line("* BYE Access revoked");
                    await _w.FlushAsync(ct);
                    return;
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_login is null ? options.AuthTimeout : options.CommandTimeout);
                using var line = await ReadCommandAsync(timeout.Token, ct);
                if (line is null)
                {
                    return;
                }

                if (!await HandleAsync(line, ct))
                {
                    _endReason = "server ended the session (LOGOUT or too many bad commands)";
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _endReason = "autologout";
            await TrySayAsync("* BYE Autologout; idle for too long");
        }
        catch (ImapProtocolException e)
        {
            // The connection cannot go on (e.g. a line over the limit): say why, and keep a trace of it.
            _endReason = "protocol error: " + e.Message;
            log.LogWarning("IMAP {Ip} {User}: closing after protocol error: {Error}", ip, _login?.Email ?? "-", e.Message);
            await TrySayAsync("* BYE " + e.Message);
        }
        catch (Exception e) when (IsStorageFailure(e))
        {
            // Message storage failed (after BlobStore's retries): a server fault, not the client leaving (BUG-078).
            _endReason = "storage error: " + e.Message;
            log.LogError(e, "IMAP {Ip} {User}: message storage failed", ip, _login?.Email ?? "-");
            await TrySayAsync("* BYE [UNAVAILABLE] Message storage is not available, try again later");
        }
        catch (Exception e) when (e is IOException or AuthenticationException or ObjectDisposedException
                                      || (e is OperationCanceledException && ct.IsCancellationRequested))
        {
            // The client went away (also in the middle of IDLE or a long FETCH): normal end, not an error.
            _endReason = "connection lost: " + e.GetType().Name + " " + e.Message;
            log.LogDebug(e, "IMAP connection from {Ip} ended", ip);
        }
        finally
        {
            if (options.Trace)
            {
                log.LogInformation("IMAP {Session} {Ip} {User} end: {Reason}", _traceId, ip, _login?.Email ?? "-", _endReason);
            }

            registry.Remove(this);
            Dispose();
        }
    }

    public void Dispose()
    {
        Unselect();
        _w?.Dispose();
        _mailboxChanged.Dispose();
    }

    private async Task TrySayAsync(string line)
    {
        try
        {
            _w.Line(line);
            await _w.FlushAsync(CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // gone already
        }
    }

    private const long PreLoginLineLiteralBytes = 128 * 1024;

    /// <summary>One command (MULTIAPPEND, CATENATE) may carry several messages; their literals together stay within this.</summary>
    private long SignedInLineLiteralBytes => 4 * options.MaxAppendBytes;

    private async ValueTask BeforeLiteralAsync(long size, bool nonSync)
    {
        if (_login is null && size > 64 * 1024)
        {
            throw new ImapProtocolException("Literal too large before authentication");
        }

        if (!nonSync)
        {
            _w.Line("+ Ready for literal data");
            await _w.FlushAsync(CancellationToken.None);
        }
    }

    private async Task<Stream> TlsAsync(Stream inner, CancellationToken ct)
    {
        // The handshake has the sign-in time limit: a client that sends nothing must not keep its connection slot (BUG-238).
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(options.AuthTimeout);
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate(),
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        }, limit.Token);
        return ssl;
    }

    /// <summary>Runs one command; false ends the connection.</summary>
    private async Task<bool> HandleAsync(ImapLine line, CancellationToken ct)
    {
        var p = new ImapParser(line);
        var tag = p.ReadWord();
        p.SkipSpaces();
        var command = p.ReadAtom(stopAtBracket: false).ToUpperInvariant();
        if (tag.Length == 0 || command.Length == 0 || tag.Any(c => c is '+' or '*' or '(' or ')' or '{' or '%' or '"' or '\\'))
        {
            _w.Line("* BAD Invalid command");
            await _w.FlushAsync(ct);
            return ++_bad < options.MaxBadCommands;
        }

        var uid = false;
        if (command == "UID")
        {
            uid = true;
            p.SkipSpaces();
            command = p.ReadAtom(stopAtBracket: false).ToUpperInvariant();
        }

        if (options.Trace)
        {
            var text = Encoding.UTF8.GetString(line.Text[0]);
            log.LogInformation("IMAP {Session} {Ip} {User} C: {Line}", _traceId, ip, _login?.Email ?? "-",
                command is "LOGIN" or "AUTHENTICATE" ? tag + " " + command + " ***" : text.Length > 300 ? text[..300] + "..." : text);
        }

        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var keepOpen = await DispatchAsync(tag, command, uid, p, ct);
            await _w.FlushAsync(ct);
            Traced(tag, "done in " + (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds + " ms");
            return keepOpen;
        }
        catch (ImapBadException e)
        {
            Traced(tag, "BAD " + e.Message);
            _w.Line(tag + " BAD " + e.Message);
            await _w.FlushAsync(ct);
            return ++_bad < options.MaxBadCommands;
        }
        catch (ImapProtocolException e)
        {
            Traced(tag, "BAD " + e.Message);
            _w.Line(tag + " BAD " + e.Message);
            await _w.FlushAsync(ct);
            return ++_bad < options.MaxBadCommands;
        }
        catch (ImapNoException e)
        {
            Traced(tag, "NO " + e.Message);
            _w.Line(tag + " NO " + (e.Code is null ? "" : "[" + e.Code + "] ") + e.Message);
            await _w.FlushAsync(ct);
            return true;
        }
        catch (MailboxAccessDeniedException)
        {
            _w.Line(tag + " NO [NOPERM] Permission denied");
            await _w.FlushAsync(ct);
            return true;
        }
    }

    private async Task<bool> DispatchAsync(string tag, string cmd, bool uid, ImapParser p, CancellationToken ct)
    {
        // Commands valid in any state.
        switch (cmd)
        {
            case "CAPABILITY":
                End(p);
                _w.Line("* CAPABILITY " + Capabilities());
                Ok(tag, "CAPABILITY completed");
                return true;
            case "NOOP":
                End(p);
                await RefreshAsync(allowExpunge: true, ct);
                Ok(tag, "NOOP completed");
                return true;
            case "LOGOUT":
                End(p);
                _w.Line("* BYE " + options.Hostname + " logging out");
                Ok(tag, "LOGOUT completed");
                return false;
            case "ID":
                p.SkipSpaces();
                _ = p.ReadValue(stopAtBracket: false);
                End(p);
                _w.Line("* ID (\"name\" \"BlueMail\" \"vendor\" \"BlueMail\" \"support-url\" \"https://" + options.Hostname + "\")");
                Ok(tag, "ID completed");
                return true;
        }

        if (_login is null)
        {
            switch (cmd)
            {
                case "STARTTLS":
                    End(p);
                    if (_tls)
                    {
                        throw new ImapBadException("TLS already active");
                    }

                    Ok(tag, "Begin TLS negotiation now");
                    await _w.FlushAsync(ct);
                    if (_reader.HasBufferedData)
                    {
                        throw new ImapProtocolException("Data received before TLS started"); // STARTTLS command injection
                    }

                    _stream = await TlsAsync(_stream, ct);
                    _reader.Stream = _stream;
                    _w.ReplaceStream(_stream);
                    _tls = true;
                    return true;
                case "LOGIN":
                    {
                        var user = AString(p);
                        var pass = AString(p);
                        End(p);
                        if (!_tls)
                        {
                            throw new ImapNoException("Use STARTTLS or port 993 first", "PRIVACYREQUIRED");
                        }

                        await SignInAsync(tag, new SaslCredentials("LOGIN", user, pass, false), ct);
                        return true;
                    }

                case "AUTHENTICATE":
                    await AuthenticateAsync(tag, p, ct);
                    return true;
                default:
                    throw new ImapBadException(cmd is "SELECT" or "EXAMINE" or "LIST" or "FETCH" ? "Not authenticated" : "Unknown command " + cmd);
            }
        }

        switch (cmd)
        {
            case "ENABLE":
                {
                    var enabled = new List<string>();
                    while (!p.AtEnd)
                    {
                        var ext = AString(p).ToUpperInvariant();
                        if (ext is "CONDSTORE" or "QRESYNC")
                        {
                            _condstore = true;
                            _qresync |= ext == "QRESYNC";
                            enabled.Add(ext);
                        }
                    }

                    _w.Line("* ENABLED" + string.Concat(enabled.Select(e => " " + e)));
                    Ok(tag, "ENABLE completed");
                    return true;
                }

            case "NAMESPACE":
                End(p);
                _w.Line("* NAMESPACE ((\"\" \"/\")) NIL NIL");
                Ok(tag, "NAMESPACE completed");
                return true;
            case "COMPRESS":
                {
                    var alg = AString(p).ToUpperInvariant();
                    End(p);
                    if (alg != "DEFLATE")
                    {
                        throw new ImapBadException("Only DEFLATE");
                    }

                    if (_w.Compressed)
                    {
                        throw new ImapNoException("Compression already active", "COMPRESSIONACTIVE");
                    }

                    Ok(tag, "DEFLATE active");
                    await _w.FlushAsync(ct);
                    if (_reader.HasBufferedData)
                    {
                        throw new ImapProtocolException("Data received before compression started");
                    }

                    _w.StartDeflate();
                    _reader.Stream = new DeflateStream(_stream, CompressionMode.Decompress, leaveOpen: true);
                    return true;
                }

            case "LIST" or "LSUB":
                await ListAsync(tag, cmd == "LSUB", p, ct);
                return true;
            case "STATUS":
                await StatusAsync(tag, p, ct);
                return true;
            case "NOTIFY":
                await NotifyAsync(tag, p, ct);
                return true;
            case "GENURLAUTH":
                await GenUrlAuthAsync(tag, p, ct);
                return true;
            case "URLFETCH":
                await UrlFetchCommandAsync(tag, p, ct);
                return true;
            case "RESETKEY":
                await ResetKeyAsync(tag, p, ct);
                return true;
            case "SELECT" or "EXAMINE":
                await SelectAsync(tag, cmd == "EXAMINE", p, ct);
                return true;
            case "CREATE":
                await CreateAsync(tag, p, ct);
                return true;
            case "DELETE":
                await DeleteAsync(tag, p, ct);
                return true;
            case "RENAME":
                await RenameAsync(tag, p, ct);
                return true;
            case "SUBSCRIBE" or "UNSUBSCRIBE":
                {
                    var name = MailboxName(p);
                    End(p);
                    var f = await FindFolderAsync(name, ct);
                    if (f is null)
                    {
                        // A subscription kept after its folder was deleted can still be removed (RFC 3501 6.3.7).
                        if (cmd == "UNSUBSCRIBE" && await WithStoreAsync(s => s.RemoveOrphanSubscriptionAsync(_access!, name, ct)))
                        {
                            Ok(tag, cmd + " completed");
                            return true;
                        }

                        // A name without a folder may be subscribed too (RFC 3501 6.3.6): kept like the name of a deleted folder,
                        // shown by LSUB / LIST (SUBSCRIBED) as \NonExistent and taken over by a folder created with that name.
                        if (cmd == "SUBSCRIBE" && name.Length > 0)
                        {
                            await WithStoreAsync(s => s.AddOrphanSubscriptionsAsync(_access!, [name], ct));
                            Ok(tag, cmd + " completed");
                            return true;
                        }

                        throw new ImapNoException("No such mailbox", "NONEXISTENT");
                    }

                    await WithStoreAsync(s => s.SetSubscribedAsync(_access!, f.LabelId, cmd == "SUBSCRIBE", ct));
                    Ok(tag, cmd + " completed");
                    return true;
                }

            case "APPEND":
                await AppendAsync(tag, p, ct);
                return true;
            case "IDLE":
                End(p);
                await IdleAsync(tag, ct);
                return true;
        }

        if (_sel is null)
        {
            throw new ImapBadException(cmd is "FETCH" or "STORE" or "SEARCH" or "SORT" or "CANCELUPDATE" or "UIDBATCHES" or "THREAD" or "COPY" or "MOVE" or "EXPUNGE" or "CLOSE" or "UNSELECT" or "CHECK"
                ? "No mailbox selected" : "Unknown command " + cmd);
        }

        switch (cmd)
        {
            case "CHECK":
                End(p);
                await RefreshAsync(allowExpunge: true, ct);
                Ok(tag, "CHECK completed");
                return true;
            case "CLOSE" or "UNSELECT":
                End(p);
                if (cmd == "CLOSE" && !_sel.ReadOnly)
                {
                    await ExpungeCoreAsync(null, report: false, ct); // RFC 3501 6.4.2: silent expunge
                }

                Unselect();
                StopWatching();
                if (_qresync)
                {
                    _w.Line("* OK [CLOSED] Previous mailbox closed"); // RFC 7162 3.2.11
                }

                Ok(tag, cmd + " completed");
                return true;
            case "EXPUNGE":
                {
                    ImapSequenceSet? set = null;
                    if (uid)
                    {
                        set = SequenceSet(p, uid: true);
                    }

                    End(p);
                    RequireWritable();
                    await ExpungeCoreAsync(set, report: true, ct);
                    Ok(tag, (_qresync ? $"[HIGHESTMODSEQ {_sel.Modseq}] " : "") + "EXPUNGE completed"); // RFC 7162 3.2.7, 3.2.9
                    return true;
                }

            case "FETCH":
                await FetchAsync(tag, uid, p, ct);
                return true;
            case "STORE":
                await StoreAsync(tag, uid, p, ct);
                return true;
            case "SEARCH":
                await SearchAsync(tag, uid, p, ct);
                return true;
            case "SORT":
                await SortAsync(tag, uid, p, ct);
                return true;
            case "UIDBATCHES" when !uid:
                UidBatches(tag, p);
                return true;
            case "CANCELUPDATE" when !uid:
                CancelUpdate(tag, p);
                return true;
            case "THREAD":
                await ThreadAsync(tag, uid, p, ct);
                return true;
            case "COPY" or "MOVE":
                await CopyAsync(tag, uid, cmd == "MOVE", p, ct);
                return true;
            default:
                throw new ImapBadException("Unknown command " + cmd);
        }
    }

    // ---- helpers ----

    private void Ok(string tag, string text) => _w.Line(tag + " OK " + text);

    private ILogger Log => log;

    /// <summary>The content of a message could not be read from S3 even after BlobStore's retries (BUG-078).</summary>
    internal static bool IsStorageFailure(Exception e) =>
        e is HttpIOException or HttpRequestException or EndOfStreamException or Amazon.S3.AmazonS3Exception
            or System.Security.Cryptography.CryptographicException;

    private void Traced(string tag, string answer)
    {
        if (options.Trace)
        {
            log.LogInformation("IMAP {Session} {Ip} {User} S: {Tag} {Answer}", _traceId, ip, _login?.Email ?? "-", tag, answer);
        }
    }

    private static void End(ImapParser p)
    {
        p.SkipSpaces();
        if (!p.AtEnd)
        {
            throw new ImapBadException("Unexpected arguments");
        }
    }

    private static string AString(ImapParser p)
    {
        p.SkipSpaces();
        if (p.AtEnd)
        {
            throw new ImapBadException("Missing argument");
        }

        return p.ReadValue(stopAtBracket: false) switch
        {
            ImapList => throw new ImapBadException("String expected"),
            ImapNil => "NIL",
            var v => v.AsText() ?? throw new ImapBadException("String too large"),
        };
    }

    private static string MailboxName(ImapParser p)
    {
        var raw = AString(p);
        var name = ModifiedUtf7.Decode(raw);
        return name.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : name;
    }

    private ImapSequenceSet SequenceSet(ImapParser p, bool uid)
    {
        p.SkipSpaces();
        var text = p.ReadAtom(stopAtBracket: false);
        if (text == "$")
        {
            return SavedSet(uid);
        }

        return ImapSequenceSet.TryParse(text, out var set) ? set : throw new ImapBadException("Invalid sequence set");
    }

    /// <summary>"$" (RFC 5182): the saved search result, as UIDs or as the current sequence numbers of those messages.</summary>
    private ImapSequenceSet SavedSet(bool uid)
    {
        var saved = _saved.ToHashSet();
        var rows = _sel!.Rows;
        return ImapSequenceSet.Of(uid ? saved : Enumerable.Range(0, rows.Count).Where(i => saved.Contains(rows[i].Uid)).Select(i => (long)i + 1));
    }

    private void RequireWritable()
    {
        if (_sel!.ReadOnly)
        {
            throw new ImapNoException("Mailbox is read-only", "READ-ONLY");
        }
    }

    private async Task<T> WithStoreAsync<T>(Func<PgMailStore, Task<T>> f)
    {
        await using var scope = services.CreateAsyncScope();
        return await f(scope.ServiceProvider.GetRequiredService<PgMailStore>());
    }

    private async Task WithStoreAsync(Func<PgMailStore, Task> f)
    {
        await using var scope = services.CreateAsyncScope();
        await f(scope.ServiceProvider.GetRequiredService<PgMailStore>());
    }

    // ---- authentication ----

    private async Task AuthenticateAsync(string tag, ImapParser p, CancellationToken ct)
    {
        var mechanism = AString(p).ToUpperInvariant();
        string? initial = null;
        p.SkipSpaces();
        if (!p.AtEnd)
        {
            initial = AString(p);
        }

        End(p);
        if (!_tls)
        {
            throw new ImapNoException("Use STARTTLS or port 993 first", "PRIVACYREQUIRED");
        }

        if (!Sasl.Mechanisms.Contains(mechanism))
        {
            throw new ImapNoException("Unsupported mechanism", "CANNOT");
        }

        async Task<byte[]> NextAsync(string challenge)
        {
            _w.Line("+ " + challenge);
            await _w.FlushAsync(ct);
            using var resp = await _reader.ReadLineAsync(null, ct) ?? throw new IOException("Connection closed during AUTHENTICATE");
            var text = Encoding.ASCII.GetString(resp.Text[0]);
            if (text == "*")
            {
                throw new ImapBadException("AUTHENTICATE cancelled");
            }

            return Sasl.FromBase64(text) ?? throw new ImapBadException("Invalid base64");
        }

        var first = initial is null ? await NextAsync(mechanism == "LOGIN" ? "VXNlcm5hbWU6" : "") : Sasl.FromBase64(initial) ?? throw new ImapBadException("Invalid base64");
        SaslCredentials? creds = mechanism switch
        {
            "PLAIN" => Sasl.Plain(first),
            "LOGIN" => new SaslCredentials("LOGIN", Encoding.UTF8.GetString(first), Encoding.UTF8.GetString(await NextAsync("UGFzc3dvcmQ6")), false),
            "XOAUTH2" => Sasl.XOAuth2(first),
            _ => Sasl.OAuthBearer(first),
        };
        if (creds is null)
        {
            throw new ImapBadException("Malformed authentication data");
        }

        await SignInAsync(tag, creds, ct, async () =>
        {
            // RFC 7628 3.2.2: error challenge, the client answers with a dummy response.
            await NextAsync(Sasl.BearerError);
        });
    }

    private async Task SignInAsync(string tag, SaslCredentials creds, CancellationToken ct, Func<Task>? bearerFailure = null)
    {
        var (login, failure) = await logins.AuthenticateAsync(creds.User, creds.Secret, creds.IsBearerToken, LoginProtocol.Imap, ip, ct);
        if (login is null)
        {
            if (creds.IsBearerToken && bearerFailure is not null)
            {
                await bearerFailure();
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct); // slows down guessing
            throw failure switch
            {
                MailLoginFailure.Locked => new ImapNoException("Too many failed attempts, try later", "UNAVAILABLE"),
                MailLoginFailure.Unavailable => new ImapNoException("Sign-in is temporarily unavailable, try later", "UNAVAILABLE"),
                MailLoginFailure.Disabled => new ImapNoException("IMAP access is not available for this account", "AUTHORIZATIONFAILED"),
                _ => new ImapNoException("Authentication failed", "AUTHENTICATIONFAILED"),
            };
        }

        if (!registry.TryAdd(this, login.UserId, options.MaxConnectionsPerUser))
        {
            throw new ImapNoException("Too many connections for this account: close one in another mail program", "LIMIT");
        }

        _access = await WithStoreAsync(s => s.OpenAsync(login.TenantId, login.UserId, null, ct));
        _login = login;
        _reader.MaxLineLiteralBytes = SignedInLineLiteralBytes;
        _w.Line(tag + " OK [CAPABILITY " + Capabilities() + "] Logged in");
    }

    public Guid? UserId => _login?.UserId;

    /// <summary>
    /// Called by the registry when the user's access changed (suspension, password change, app password revoked): the
    /// connection is closed now, also in the middle of IDLE (PROMPT 7.3). Only the stream is touched from this thread.
    /// </summary>
    public async Task RecheckAsync()
    {
        if (_login is not null && await logins.StillValidAsync(_login, CancellationToken.None))
        {
            await logins.StillUsedAsync(_login, LoginProtocol.Imap);
        }
        else if (_login is not null)
        {
            _revoked = true;
            _mailboxChanged.Release();
            try
            {
                await _stream.DisposeAsync();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // already closing
            }
        }
    }

    public Guid? WatchedMailbox => _sel is null ? null : _access?.MailboxId;

    public void MailboxChanged() => _mailboxChanged.Release();
}
