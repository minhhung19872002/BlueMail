using System.Globalization;
using System.Text;
using BlueMail.MailStore;
using BlueMail.Mime;
using BlueMail.Protocols.Imap;

namespace BlueMail.Imap;

internal sealed partial class ImapSession
{
    private abstract record Crit;
    private sealed record And(List<Crit> Items) : Crit;
    private sealed record Or(Crit A, Crit B) : Crit;
    private sealed record Not(Crit A) : Crit;
    private sealed record Flag(string Name, bool Value) : Crit;
    private sealed record Keyword(string Name, bool Value) : Crit;
    private sealed record Seq(ImapSequenceSet Set, bool Uid) : Crit;
    private sealed record Size(long Bytes, bool Larger) : Crit;
    private sealed record Date(DateOnly Day, string Op, bool Sent) : Crit;
    private sealed record Field(string Name, string Text) : Crit;
    private sealed record Text(string Value, bool BodyOnly) : Crit;
    private sealed record Modseq(long Value) : Crit;
    private sealed record All : Crit;
    private sealed record RecentCrit : Crit;

    private async Task SearchAsync(string tag, bool uid, ImapParser p, CancellationToken ct)
    {
        p.SkipSpaces();
        var values = p.ReadAll();
        var i = 0;

        // ESEARCH (RFC 4731): SEARCH RETURN (MIN MAX ALL COUNT) answers with one untagged ESEARCH instead of SEARCH.
        HashSet<string>? returns = null;
        if (values.Count > 1 && values[0] is ImapAtom r && r.Is("RETURN") && values[1] is ImapList options)
        {
            returns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var o in options.Items)
            {
                var name = (o.AsText() ?? "").ToUpperInvariant();
                if (name is not ("MIN" or "MAX" or "ALL" or "COUNT" or "SAVE"))
                {
                    throw new ImapBadException("Unknown search return option");
                }

                returns.Add(name);
            }

            if (returns.Count == 0)
            {
                returns.Add("ALL"); // RETURN () means ALL (RFC 4731 3.1)
            }

            i = 2;
        }

        if (values.Count > i + 1 && (values[i].AsText() ?? "").Equals("CHARSET", StringComparison.OrdinalIgnoreCase))
        {
            var cs = (values[i + 1].AsText() ?? "").ToUpperInvariant();
            if (cs is not ("UTF-8" or "US-ASCII"))
            {
                throw new ImapNoException("Charset not supported", "BADCHARSET (UTF-8 US-ASCII)");
            }

            i += 2;
        }

        var save = returns?.Contains("SAVE") == true;
        if (save)
        {
            _saved = []; // a failed search leaves "$" empty (RFC 5182 2.1)
        }

        var (root, hits) = await MatchAsync(values, i, ct);
        var numbers = hits.Select(h => uid ? h.Row.Uid : h.Seq).ToList();
        if (save)
        {
            // With MIN and/or MAX alone only those messages are saved (RFC 5182 2.4).
            var only = !returns!.Contains("ALL") && !returns.Contains("COUNT") && (returns.Contains("MIN") || returns.Contains("MAX"));
            _saved = hits.Count == 0 ? []
                : only ? [.. new[] { returns.Contains("MIN") ? hits[0].Row.Uid : 0, returns.Contains("MAX") ? hits[^1].Row.Uid : 0 }.Where(u => u > 0).Distinct()]
                : [.. hits.Select(h => h.Row.Uid)];
        }

        if (returns is not null)
        {
            if (returns.Any(r => r != "SAVE")) // RETURN (SAVE) alone answers with no untagged result
            {
                _w.Line(Esearch(tag, uid, returns, hits, numbers, ContainsModseq(root)));
            }
        }
        else
        {
            var modseq = ContainsModseq(root) && hits.Count > 0 ? $" (MODSEQ {hits.Max(h => h.Row.Modseq)})" : "";
            _w.Line("* SEARCH" + string.Concat(numbers.Select(x => " " + x.ToString(CultureInfo.InvariantCulture))) + modseq);
        }

        await RefreshAsync(allowExpunge: uid, ct);
        Ok(tag, (uid ? "UID " : "") + "SEARCH completed");
    }

    /// <summary>The search criteria from <paramref name="i"/> on, and the messages of the selected folder that match them.</summary>
    private async Task<(Crit Root, List<(int Seq, ImapMessageRow Row)> Hits)> MatchAsync(List<ImapValue> values, int i, CancellationToken ct)
    {
        var items = new List<Crit>();
        while (i < values.Count)
        {
            items.Add(ParseCrit(values, ref i));
        }

        if (items.Count == 0)
        {
            throw new ImapBadException("Missing search criteria");
        }

        var root = new And(items);
        var rows = _sel!.Rows;
        var ctx = new SearchContext(this, rows, ct);
        var hits = new List<(int Seq, ImapMessageRow Row)>();
        for (var n = 0; n < rows.Count; n++)
        {
            if (await ctx.EvalAsync(root, n))
            {
                hits.Add((n + 1, rows[n]));
            }
        }

        return (root, hits);
    }

    // ---- SORT (RFC 5256 3, SORT=DISPLAY RFC 5957) ----

    private static readonly HashSet<string> SortKeys = new(StringComparer.Ordinal) { "ARRIVAL", "CC", "DATE", "FROM", "SIZE", "SUBJECT", "TO", "DISPLAYFROM", "DISPLAYTO" };

    private async Task SortAsync(string tag, bool uid, ImapParser p, CancellationToken ct)
    {
        p.SkipSpaces();
        var values = p.ReadAll();

        // ESORT (RFC 5267 3): SORT RETURN (MIN MAX ALL COUNT) answers with ESEARCH; ALL keeps the sort order.
        HashSet<string>? returns = null;
        if (values.Count > 1 && values[0] is ImapAtom r && r.Is("RETURN") && values[1] is ImapList options)
        {
            returns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var o in options.Items)
            {
                var option = (o.AsText() ?? "").ToUpperInvariant();
                if (option is not ("MIN" or "MAX" or "ALL" or "COUNT"))
                {
                    throw new ImapBadException("Unknown sort return option");
                }

                returns.Add(option);
            }

            if (returns.Count == 0)
            {
                returns.Add("ALL");
            }

            values = values[2..];
        }

        if (values.Count < 3 || values[0] is not ImapList program)
        {
            throw new ImapBadException("SORT needs (criteria) charset search-keys");
        }

        var keys = new List<(string Key, bool Reverse)>();
        var reverse = false;
        foreach (var v in program.Items)
        {
            var k = (v.AsText() ?? "").ToUpperInvariant();
            if (k == "REVERSE" && !reverse)
            {
                reverse = true;
                continue;
            }

            if (!SortKeys.Contains(k))
            {
                throw new ImapBadException("Unknown sort criterion");
            }

            keys.Add((k, reverse));
            reverse = false;
        }

        if (keys.Count == 0 || reverse)
        {
            throw new ImapBadException("Invalid sort criteria");
        }

        var cs = (values[1].AsText() ?? "").ToUpperInvariant();
        if (cs is not ("UTF-8" or "US-ASCII"))
        {
            throw new ImapNoException("Charset not supported", "BADCHARSET (UTF-8 US-ASCII)");
        }

        var (_, hits) = await MatchAsync(values, 2, ct);
        IReadOnlyDictionary<Guid, ImapSortMeta> meta = keys.Any(k => k.Key is not ("ARRIVAL" or "SIZE"))
            ? await WithStoreAsync(s => s.ImapSortMetaAsync(_access!, hits.Select(h => h.Row.MessageId).ToList(), ct))
            : new Dictionary<Guid, ImapSortMeta>();
        var sorted = ImapSort.Order(hits.Select(h => new ImapSort.Item(h.Seq, h.Row, meta.GetValueOrDefault(h.Row.MessageId))).ToList(), keys);
        var numbers = sorted.Select(x => uid ? x.Row.Uid : x.Seq).ToList();
        if (returns is not null)
        {
            _w.Line(Esearch(tag, uid, returns, [.. sorted.Select(x => (x.Seq, x.Row))], numbers, withModseq: false, ordered: true));
        }
        else
        {
            _w.Line("* SORT" + string.Concat(numbers.Select(x => " " + x.ToString(CultureInfo.InvariantCulture))));
        }
        await RefreshAsync(allowExpunge: uid, ct);
        Ok(tag, (uid ? "UID " : "") + "SORT completed");
    }

    // ---- THREAD (RFC 5256 3, 4) ----

    private async Task ThreadAsync(string tag, bool uid, ImapParser p, CancellationToken ct)
    {
        p.SkipSpaces();
        var values = p.ReadAll();
        if (values.Count < 3)
        {
            throw new ImapBadException("THREAD needs algorithm charset search-keys");
        }

        var algorithm = (values[0].AsText() ?? "").ToUpperInvariant();
        if (algorithm is not ("ORDEREDSUBJECT" or "REFERENCES"))
        {
            throw new ImapBadException("Unknown threading algorithm");
        }

        var cs = (values[1].AsText() ?? "").ToUpperInvariant();
        if (cs is not ("UTF-8" or "US-ASCII"))
        {
            throw new ImapNoException("Charset not supported", "BADCHARSET (UTF-8 US-ASCII)");
        }

        var (_, hits) = await MatchAsync(values, 2, ct);
        var meta = await WithStoreAsync(s => s.ImapThreadMetaAsync(_access!, hits.Select(h => h.Row.MessageId).ToList(), ct));
        var messages = hits.Select(h =>
        {
            var m = meta.GetValueOrDefault(h.Row.MessageId);
            return new ImapThread.Message(h.Seq, uid ? h.Row.Uid : h.Seq, m?.MessageId, m?.InReplyTo, m?.References ?? [], m?.Subject ?? "",
                m?.SentAt ?? h.Row.ReceivedAt);
        }).ToList();
        var list = algorithm == "REFERENCES" ? ImapThread.References(messages) : ImapThread.OrderedSubject(messages);
        _w.Line("* THREAD" + (list.Length > 0 ? " " + list : ""));
        await RefreshAsync(allowExpunge: uid, ct);
        Ok(tag, (uid ? "UID " : "") + "THREAD completed");
    }

    /// <summary>
    /// "* ESEARCH (TAG "t") [UID] [MIN n] [MAX n] [ALL set] [COUNT n] [MODSEQ m]" (RFC 4731 3.1). Nothing found: only COUNT 0.
    /// With a MODSEQ criterion (RFC 7162 3.1.5) MODSEQ is the highest of the messages returned: all hits for ALL/COUNT,
    /// else those named by MIN/MAX.
    /// </summary>
    internal static string Esearch(string tag, bool uid, IReadOnlySet<string> returns, IReadOnlyList<(int Seq, ImapMessageRow Row)> hits,
        IReadOnlyList<long> numbers, bool withModseq, bool ordered = false)
    {
        var sb = new StringBuilder("* ESEARCH (TAG ").Append(ImapArgs.TryQuote(tag) ?? "\"\"").Append(')');
        if (uid)
        {
            sb.Append(" UID");
        }

        if (hits.Count > 0)
        {
            if (returns.Contains("MIN"))
            {
                sb.Append(" MIN ").Append(numbers.Min().ToString(CultureInfo.InvariantCulture));
            }

            if (returns.Contains("MAX"))
            {
                sb.Append(" MAX ").Append(numbers.Max().ToString(CultureInfo.InvariantCulture));
            }

            if (returns.Contains("ALL"))
            {
                sb.Append(" ALL ").Append(NumberSet(numbers, ordered));
            }
        }

        if (returns.Contains("COUNT"))
        {
            sb.Append(" COUNT ").Append(hits.Count.ToString(CultureInfo.InvariantCulture));
        }

        if (withModseq && hits.Count > 0)
        {
            var named = returns.Contains("ALL") || returns.Contains("COUNT")
                ? hits
                : hits.Where((_, k) => numbers[k] == numbers.Min() && returns.Contains("MIN") || numbers[k] == numbers.Max() && returns.Contains("MAX")).ToList();
            sb.Append(" MODSEQ ").Append(named.Max(h => h.Row.Modseq).ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>A sequence-set "1:5,9" (RFC 3501 9), shortest form.</summary>
    /// <summary>A sequence-set of the numbers; <paramref name="ordered"/> keeps their order (ESORT ALL) and joins only ascending runs.</summary>
    private static string NumberSet(IEnumerable<long> values, bool ordered = false)
    {
        var sorted = ordered ? values.ToList() : values.Distinct().Order().ToList();
        var sb = new StringBuilder();
        for (var a = 0; a < sorted.Count;)
        {
            var b = a;
            while (b + 1 < sorted.Count && sorted[b + 1] == sorted[b] + 1)
            {
                b++;
            }

            sb.Append(sb.Length > 0 ? "," : "").Append(sorted[a].ToString(CultureInfo.InvariantCulture));
            if (b > a)
            {
                sb.Append(':').Append(sorted[b].ToString(CultureInfo.InvariantCulture));
            }

            a = b + 1;
        }

        return sb.ToString();
    }

    private static bool ContainsModseq(Crit c) => c switch
    {
        Modseq => true,
        And a => a.Items.Any(ContainsModseq),
        Or o => ContainsModseq(o.A) || ContainsModseq(o.B),
        Not n => ContainsModseq(n.A),
        _ => false,
    };

    private Crit ParseCrit(List<ImapValue> v, ref int i)
    {
        if (i >= v.Count)
        {
            throw new ImapBadException("Incomplete search");
        }

        var x = v[i++];
        if (x is ImapList list)
        {
            var inner = new List<Crit>();
            var j = 0;
            var items = list.Items.ToList();
            while (j < items.Count)
            {
                inner.Add(ParseCrit(items, ref j));
            }

            return new And(inner);
        }

        var key = (x.AsText() ?? throw new ImapBadException("Invalid search key")).ToUpperInvariant();
        string Arg(ref int k) => k < v.Count
            ? v[k++] switch { ImapNil => "NIL", ImapList => throw new ImapBadException("Invalid argument"), var a => a.AsText() ?? throw new ImapBadException("Argument too large") }
            : throw new ImapBadException("Missing argument");
        DateOnly Day(ref int k)
        {
            var t = Arg(ref k);
            return DateOnly.TryParseExact(t, ["d-MMM-yyyy", "dd-MMM-yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d : throw new ImapBadException("Invalid date");
        }

        switch (key)
        {
            case "ALL": return new All();
            case "ANSWERED": return new Flag("\\Answered", true);
            case "UNANSWERED": return new Flag("\\Answered", false);
            case "DELETED": return new Flag("\\Deleted", true);
            case "UNDELETED": return new Flag("\\Deleted", false);
            case "DRAFT": return new Flag("\\Draft", true);
            case "UNDRAFT": return new Flag("\\Draft", false);
            case "FLAGGED": return new Flag("\\Flagged", true);
            case "UNFLAGGED": return new Flag("\\Flagged", false);
            case "SEEN": return new Flag("\\Seen", true);
            case "OLD": return new Not(new RecentCrit());
            case "UNSEEN": return new Flag("\\Seen", false);
            case "NEW": return new And([new RecentCrit(), new Flag("\\Seen", false)]);
            case "RECENT": return new RecentCrit();
            case "KEYWORD": return new Keyword(Arg(ref i), true);
            case "UNKEYWORD": return new Keyword(Arg(ref i), false);
            case "LARGER": return new Size(long.Parse(Arg(ref i), NumberStyles.None, CultureInfo.InvariantCulture), true);
            case "SMALLER": return new Size(long.Parse(Arg(ref i), NumberStyles.None, CultureInfo.InvariantCulture), false);
            case "BEFORE" or "ON" or "SINCE": return new Date(Day(ref i), key, false);
            case "SENTBEFORE" or "SENTON" or "SENTSINCE": return new Date(Day(ref i), key[4..], true);
            case "FROM" or "TO" or "CC" or "BCC" or "SUBJECT": return new Field(key, Arg(ref i));
            case "HEADER": { var name = Arg(ref i); return new Field("HEADER:" + name, Arg(ref i)); }
            case "BODY": return new Text(Arg(ref i), true);
            case "TEXT": return new Text(Arg(ref i), false);
            case "UID":
                {
                    var arg = Arg(ref i);
                    return arg == "$" ? new Seq(SavedSet(uid: true), true)
                        : ImapSequenceSet.TryParse(arg, out var us) ? new Seq(us, true) : throw new ImapBadException("Invalid UID set");
                }

            case "$": return new Seq(SavedSet(uid: true), true);
            case "NOT": return new Not(ParseCrit(v, ref i));
            case "OR": { var a = ParseCrit(v, ref i); return new Or(a, ParseCrit(v, ref i)); }
            case "MODSEQ":
                {
                    // MODSEQ ["entry" type] value (RFC 7162 3.1.5): entry names are accepted and ignored.
                    var first = Arg(ref i);
                    if (!long.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
                    {
                        _ = Arg(ref i);
                        ms = long.Parse(Arg(ref i), NumberStyles.None, CultureInfo.InvariantCulture);
                    }

                    EnableCondstore();
                    return new Modseq(ms);
                }

            default:
                return ImapSequenceSet.TryParse(key, out var set) ? new Seq(set, false) : throw new ImapBadException("Unknown search key " + key);
        }
    }

    /// <summary>
    /// Evaluates criteria. In folders up to <see cref="ExactLimit"/> messages, text criteria read the stored messages and
    /// match substrings of decoded header fields and text parts (RFC 3501 6.4.4), and SENT* use the Date header in its own
    /// time zone. Larger folders use the indexed columns and the word index (docs/00 D24).
    /// </summary>
    private sealed class SearchContext(ImapSession s, List<ImapMessageRow> rows, CancellationToken ct)
    {
        public const int ExactLimit = 5000;
        private readonly bool _exact = rows.Count <= ExactLimit;
        private IReadOnlyDictionary<Guid, ImapSearchMeta>? _meta;
        private readonly Dictionary<string, IReadOnlySet<Guid>> _text = [];
        private readonly Dictionary<Guid, (MimeMessage Message, byte[] Raw, string? Body)> _messages = [];

        public async Task<bool> EvalAsync(Crit c, int n)
        {
            var r = rows[n];
            switch (c)
            {
                case All: return true;
                case RecentCrit: return s._sel!.Recent.Contains(r.Uid);
                case And a:
                    foreach (var x in a.Items)
                    {
                        if (!await EvalAsync(x, n))
                        {
                            return false;
                        }
                    }

                    return true;
                case Or o: return await EvalAsync(o.A, n) || await EvalAsync(o.B, n);
                case Not x: return !await EvalAsync(x.A, n);
                case Flag f:
                    return f.Name switch
                    {
                        "\\Answered" => r.Answered,
                        "\\Deleted" => r.Deleted,
                        "\\Draft" => r.Draft,
                        "\\Flagged" => r.Flagged,
                        _ => r.Seen,
                    } == f.Value;
                case Keyword k:
                    var hasKey = k.Name.Equals("$Forwarded", StringComparison.OrdinalIgnoreCase) ? r.Forwarded : r.Keywords.Contains(k.Name, StringComparer.OrdinalIgnoreCase);
                    return hasKey == k.Value;
                case Seq q: return q.Uid ? q.Set.Contains(r.Uid, rows[^1].Uid) : q.Set.Contains(n + 1, rows.Count);
                case Size z: return z.Larger ? r.Size > z.Bytes : r.Size < z.Bytes;
                case Modseq m: return r.Modseq >= m.Value;
                case Date d:
                    {
                        DateOnly? day;
                        if (!d.Sent)
                        {
                            day = DateOnly.FromDateTime(r.ReceivedAt.UtcDateTime);
                        }
                        else if (_exact)
                        {
                            var sent = (await MessageAsync(r.MessageId)).Message.Date;
                            day = sent is { } dt ? DateOnly.FromDateTime(dt.DateTime) : null; // the date as written, in its own zone
                        }
                        else
                        {
                            var sent = (await MetaAsync()).GetValueOrDefault(r.MessageId)?.SentAt;
                            day = sent is { } dt ? DateOnly.FromDateTime(dt.UtcDateTime) : null;
                        }

                        if (day is not { } dd)
                        {
                            return false;
                        }

                        return d.Op switch { "BEFORE" => dd < d.Day, "ON" => dd == d.Day, _ => dd >= d.Day };
                    }

                case Field f when f.Name.StartsWith("HEADER:", StringComparison.Ordinal):
                    {
                        var m = (await MessageAsync(r.MessageId)).Message;
                        return m.Headers.All(f.Name[7..]).Any(x => f.Text.Length == 0 || Has(x, f.Text));
                    }

                case Field f when _exact:
                    {
                        var m = (await MessageAsync(r.MessageId)).Message;
                        var name = f.Name switch { "FROM" => "From", "TO" => "To", "CC" => "Cc", "BCC" => "Bcc", _ => "Subject" };
                        return m.Headers.All(name).Any(x => Has(x, f.Text));
                    }

                case Field f:
                    {
                        var m = (await MetaAsync()).GetValueOrDefault(r.MessageId);
                        var value = m is null ? "" : f.Name switch
                        {
                            "FROM" => m.From,
                            "TO" => m.To,
                            "CC" => m.Cc,
                            "BCC" => m.Bcc,
                            _ => m.Subject,
                        };
                        return value.Contains(f.Text, StringComparison.OrdinalIgnoreCase);
                    }

                case Text t when _exact:
                    {
                        var (m, _, body) = await MessageAsync(r.MessageId);
                        if (body!.Contains(t.Value, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        return !t.BodyOnly && m.Headers.Any(h => Has(h, t.Value) || h.Name.Contains(t.Value, StringComparison.OrdinalIgnoreCase));
                    }

                case Text t:
                    {
                        var key = (t.BodyOnly ? "B:" : "T:") + t.Value;
                        if (!_text.TryGetValue(key, out var set))
                        {
                            set = await s.WithStoreAsync(st => st.ImapTextMatchAsync(s._access!, rows.Select(x => x.MessageId).ToList(), t.Value, ct));
                            _text[key] = set;
                        }

                        if (set.Contains(r.MessageId))
                        {
                            return true;
                        }

                        if (t.BodyOnly)
                        {
                            return false;
                        }

                        var m = (await MetaAsync()).GetValueOrDefault(r.MessageId);
                        return m is not null && (m.From + m.To + m.Cc + m.Subject).Contains(t.Value, StringComparison.OrdinalIgnoreCase);
                    }

                default:
                    return false;
            }
        }

        /// <summary>A header field contains the text: decoded (encoded words) or as written.</summary>
        private static bool Has(HeaderField h, string text) =>
            h.Text().Contains(text, StringComparison.OrdinalIgnoreCase) || h.Value().Contains(text, StringComparison.OrdinalIgnoreCase)
            || (h.Name.ToUpperInvariant() is "FROM" or "TO" or "CC" or "BCC" or "SENDER" or "REPLY-TO"
                && AddressParser.Parse(h.Value()).Any(a => a.Address.Contains(text, StringComparison.OrdinalIgnoreCase)
                                                          || (a.Name ?? "").Contains(text, StringComparison.OrdinalIgnoreCase)));

        private async Task<IReadOnlyDictionary<Guid, ImapSearchMeta>> MetaAsync() =>
            _meta ??= await s.WithStoreAsync(st => st.ImapMetaAsync(s._access!, rows.Select(x => x.MessageId).ToList(), ct));

        private async Task<(MimeMessage Message, byte[] Raw, string? Body)> MessageAsync(Guid id)
        {
            if (!_messages.TryGetValue(id, out var e))
            {
                using var ms = new MemoryStream();
                byte[] raw;
                try
                {
                    await s.WithStoreAsync(st => st.CopyRawAsync(s._access!, id, ms, ct));
                    raw = ms.ToArray();
                }
                catch (Exception x) when (IsStorageFailure(x))
                {
                    // Content lost in storage (BUG-078): search what the database keeps of it, as for large folders.
                    s.Log.LogError(x, "IMAP {User}: content of message {MessageId} could not be read", s._login?.Email ?? "-", id);
                    var meta = (await MetaAsync()).GetValueOrDefault(id);
                    raw = Encoding.UTF8.GetBytes(meta is null ? "\r\n" :
                        $"From: {meta.From}\r\nTo: {meta.To}\r\nCc: {meta.Cc}\r\nBcc: {meta.Bcc}\r\nSubject: {meta.Subject}\r\n"
                        + (meta.SentAt is { } sent ? "Date: " + sent.ToString("r", CultureInfo.InvariantCulture) + "\r\n" : "") + "\r\n");
                }

                var m = MimeMessage.Parse(raw);
                var source = new MemoryStream(raw, writable: false);
                var body = new StringBuilder();
                foreach (var part in m.Root.Walk().Where(p => p.IsLeaf))
                {
                    if (part.MediaType.StartsWith("text/", StringComparison.Ordinal))
                    {
                        body.Append(part.ReadText(source)).Append('\n');
                    }
                }

                e = (m, raw, body.ToString());
                _messages[id] = e;
            }

            return e;
        }
    }
}
