using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BlueMail.Domain.Mail;
using BlueMail.MailStore;
using BlueMail.Mime;
using BlueMail.Protocols.Imap;

namespace BlueMail.Imap;

internal sealed partial class ImapSession
{
    /// <summary>System labels shown as folders, with their names and RFC 6154 attributes. Others (Snoozed, tabs) stay web-only.</summary>
    private static readonly Dictionary<string, (string Name, string? Use)> SystemFolders = new()
    {
        [SystemLabels.Inbox] = ("INBOX", null),
        [SystemLabels.Sent] = ("Sent", "\\Sent"),
        [SystemLabels.Drafts] = ("Drafts", "\\Drafts"),
        [SystemLabels.Spam] = ("Spam", "\\Junk"),
        [SystemLabels.Trash] = ("Trash", "\\Trash"),
        [SystemLabels.Starred] = ("Starred", "\\Flagged"),
        [SystemLabels.Important] = ("Important", "\\Important"),
        [SystemLabels.AllMail] = ("All Mail", "\\All"),
    };

    private async Task<List<Folder>> FoldersAsync(CancellationToken ct, MailboxAccess? access = null)
    {
        access ??= _access!;
        var (labels, unsubscribed) = await WithStoreAsync(async s => (await s.GetLabelsAsync(access, ct), await s.UnsubscribedAsync(access, ct)));
        var byId = labels.ToDictionary(l => l.Id);
        string Path(LabelSummary l)
        {
            var parts = new List<string> { l.Name };
            var parent = l.ParentId;
            for (var guard = 0; parent is { } p && byId.TryGetValue(p, out var pl) && guard < PgMailStore.MaxLabelDepth; guard++)
            {
                parts.Insert(0, pl.Name);
                parent = pl.ParentId;
            }

            return string.Join('/', parts);
        }

        var withChildren = labels.Where(l => l.ParentId is not null).Select(l => l.ParentId!.Value).ToHashSet(); // not a scan per label (BUG-175)
        var folders = new List<Folder>();
        foreach (var l in labels)
        {
            if (l.SystemKey is { } key)
            {
                if (SystemFolders.TryGetValue(key, out var sf))
                {
                    folders.Add(new Folder(l.Id, key, sf.Name, sf.Use, !unsubscribed.Contains(l.Id), false));
                }

                continue;
            }

            folders.Add(new Folder(l.Id, null, Path(l), null, !unsubscribed.Contains(l.Id), withChildren.Contains(l.Id)));
        }

        return folders;
    }

    private async Task<Folder?> FindFolderAsync(string name, CancellationToken ct) =>
        (await FoldersAsync(ct)).FirstOrDefault(f => f.SystemKey == SystemLabels.Inbox ? name.Equals("INBOX", StringComparison.OrdinalIgnoreCase) : f.Name == name);

    // ---- LIST / LSUB (RFC 3501 6.3.8-9, RFC 5258, RFC 6154) ----

    private static readonly HashSet<string> SelectionOptions = new(StringComparer.OrdinalIgnoreCase) { "SUBSCRIBED", "REMOTE", "RECURSIVEMATCH", "SPECIAL-USE" };
    private static readonly HashSet<string> ReturnOptions = new(StringComparer.OrdinalIgnoreCase) { "SUBSCRIBED", "CHILDREN", "SPECIAL-USE" };

    private async Task ListAsync(string tag, bool lsub, ImapParser p, CancellationToken ct)
    {
        var selection = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        p.SkipSpaces();
        if (!lsub && p.Peek() == '(')
        {
            foreach (var v in p.ReadValue(stopAtBracket: false).AsList())
            {
                var o = v.AsText() ?? "";
                if (!SelectionOptions.Contains(o))
                {
                    throw new ImapBadException("Unknown selection option " + o);
                }

                selection.Add(o);
            }

            // RFC 5258 3.1: RECURSIVEMATCH needs another option that selects something (REMOTE alone does not).
            if (selection.Contains("RECURSIVEMATCH") && !selection.Contains("SUBSCRIBED") && !selection.Contains("SPECIAL-USE"))
            {
                throw new ImapBadException("RECURSIVEMATCH needs a selection option");
            }
        }

        var reference = ModifiedUtf7.Decode(AString(p));
        p.SkipSpaces();
        var patterns = new List<string>();
        if (p.Peek() == '(')
        {
            patterns.AddRange(p.ReadValue(stopAtBracket: false).AsList().Select(v => ModifiedUtf7.Decode(v.AsText() ?? "")));
        }
        else
        {
            patterns.Add(ModifiedUtf7.Decode(AString(p)));
        }

        var returns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        p.SkipSpaces();
        if (!p.AtEnd)
        {
            if (!AString(p).Equals("RETURN", StringComparison.OrdinalIgnoreCase))
            {
                throw new ImapBadException("RETURN expected");
            }

            p.SkipSpaces();
            foreach (var v in p.ReadValue(stopAtBracket: false).AsList())
            {
                var o = v.AsText() ?? "";
                if (!ReturnOptions.Contains(o))
                {
                    throw new ImapBadException("Unknown return option " + o);
                }

                returns.Add(o);
            }
        }

        End(p);
        var verb = lsub ? "LSUB" : "LIST";
        if (patterns.Count == 1 && patterns[0].Length == 0)
        {
            _w.Line($"* {verb} (\\Noselect) \"/\" \"\""); // hierarchy delimiter request
            Ok(tag, verb + " completed");
            return;
        }

        var folders = await FoldersAsync(ct);
        bool Match(string name) => patterns.Any(pat => Matches(reference + pat, name));
        var subscribedOnly = lsub || selection.Contains("SUBSCRIBED");
        var specialOnly = selection.Contains("SPECIAL-USE");
        var recursive = selection.Contains("RECURSIVEMATCH");
        var showSubscribed = !lsub && (subscribedOnly || returns.Contains("SUBSCRIBED"));
        foreach (var f in folders)
        {
            var matches = Match(f.Name);
            var selected = (!subscribedOnly || f.Subscribed) && (!specialOnly || f.SpecialUse is not null);
            var attrs = new List<string> { f.HasChildren ? "\\HasChildren" : "\\HasNoChildren" };
            if (f.SpecialUse is { } use)
            {
                attrs.Add(use);
            }

            if (showSubscribed && f.Subscribed)
            {
                attrs.Add("\\Subscribed");
            }

            if (matches && selected)
            {
                _w.Raw($"* {verb} ({string.Join(' ', attrs)}) \"/\" ").Str(f.Wire).Raw("\r\n");
                continue;
            }

            if (!matches || !subscribedOnly || f.Subscribed)
            {
                continue;
            }

            // A parent that is not subscribed itself but has subscribed descendants not matched by the patterns:
            // CHILDINFO with RECURSIVEMATCH (RFC 5258 3.5), \Noselect in LSUB for '%' (RFC 3501 6.3.9).
            var hidden = folders.Where(c => c.Name.StartsWith(f.Name + "/", StringComparison.Ordinal) && c.Subscribed && !Match(c.Name)).ToList();
            if (hidden.Count == 0)
            {
                continue;
            }

            if (lsub)
            {
                _w.Raw("* LSUB (\\Noselect) \"/\" ").Str(f.Wire).Raw("\r\n");
            }
            else if (recursive)
            {
                attrs.Remove("\\Subscribed");
                _w.Raw($"* LIST ({string.Join(' ', attrs)}) \"/\" ").Str(f.Wire).Raw(" (CHILDINFO (\"SUBSCRIBED\"))\r\n");
            }
        }

        // Subscribed names whose folders were deleted (RFC 3501 6.3.6): LSUB shows them \Noselect, LIST (SUBSCRIBED) as
        // \NonExistent, which implies \NoSelect (RFC 5258 3).
        if (subscribedOnly && !specialOnly)
        {
            var existing = folders.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var name in await WithStoreAsync(s => s.OrphanSubscriptionsAsync(_access!, ct)))
            {
                if (!existing.Contains(name) && Match(name))
                {
                    _w.Raw(lsub ? "* LSUB (\\Noselect) \"/\" " : "* LIST (\\Subscribed \\NonExistent) \"/\" ").Str(ModifiedUtf7.Encode(name)).Raw("\r\n");
                }
            }
        }

        Ok(tag, verb + " completed");
    }

    /// <summary>'*' matches anything, '%' anything but the delimiter (RFC 3501 6.3.8). INBOX is case-insensitive.</summary>
    internal static bool Matches(string pattern, string name)
    {
        var rx = "^" + string.Concat(pattern.Select(c => c switch
        {
            '*' => ".*",
            '%' => "[^/]*",
            _ => Regex.Escape(c.ToString()),
        })) + "$";
        // The client writes the pattern: "*a*a*…" backtracked until the timeout, whose exception ended the session (BUG-165).
        var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | (name == "INBOX" ? RegexOptions.IgnoreCase : RegexOptions.None);
        return Regex.IsMatch(name, rx, options);
    }

    // ---- STATUS ----

    private async Task StatusAsync(string tag, ImapParser p, CancellationToken ct)
    {
        var name = MailboxName(p);
        p.SkipSpaces();
        var items = p.ReadValue(stopAtBracket: false).AsList().Select(v => (v.AsText() ?? "").ToUpperInvariant()).ToList();
        End(p);
        var f = await FindFolderAsync(name, ct) ?? throw new ImapNoException("No such mailbox", "NONEXISTENT");
        var st = await WithStoreAsync(s => s.ImapStatusAsync(_access!, f.LabelId, ct));
        var parts = new List<string>();
        foreach (var item in items)
        {
            parts.Add(item switch
            {
                "MESSAGES" => "MESSAGES " + st.Messages,
                "RECENT" => "RECENT " + (RecentSeen.TryGetValue(f.LabelId, out var seen) ? Math.Max(0, st.UidNext - 1 - seen) : 0).ToString(CultureInfo.InvariantCulture),
                "UIDNEXT" => "UIDNEXT " + st.UidNext,
                "UIDVALIDITY" => "UIDVALIDITY " + st.UidValidity,
                "UNSEEN" => "UNSEEN " + st.Unseen,
                "HIGHESTMODSEQ" => "HIGHESTMODSEQ " + st.HighestModseq,
                "SIZE" => "SIZE " + st.Size,
                _ => throw new ImapBadException("Unknown STATUS item " + item),
            });
        }

        _w.Raw("* STATUS ").Str(f.Wire).Raw(" (" + string.Join(' ', parts) + ")\r\n");
        Ok(tag, "STATUS completed");
    }

    // ---- SELECT / EXAMINE (+ CONDSTORE, QRESYNC) ----

    private async Task SelectAsync(string tag, bool readOnly, ImapParser p, CancellationToken ct)
    {
        var name = MailboxName(p);
        long? qValidity = null, qModseq = null;
        ImapSequenceSet? qKnown = null;
        p.SkipSpaces();
        if (p.Peek() == '(')
        {
            var ps = p.ReadValue(stopAtBracket: false).AsList();
            for (var i = 0; i < ps.Count; i++)
            {
                switch ((ps[i].AsText() ?? "").ToUpperInvariant())
                {
                    case "CONDSTORE":
                        _condstore = true;
                        break;
                    case "QRESYNC":
                        if (!_qresync)
                        {
                            throw new ImapBadException("QRESYNC not enabled");
                        }

                        var q = i + 1 < ps.Count ? ps[++i].AsList() : [];
                        qValidity = q.Count > 0 ? q[0].AsNumber() : null;
                        qModseq = q.Count > 1 ? q[1].AsNumber() : null;
                        if (q.Count > 2 && q[2].AsText() is { } known && ImapSequenceSet.TryParse(known, out var ks))
                        {
                            qKnown = ks;
                        }

                        if (qValidity is null || qModseq is null)
                        {
                            throw new ImapBadException("QRESYNC needs UIDVALIDITY and MODSEQ");
                        }

                        break;
                    default:
                        throw new ImapBadException("Unknown SELECT parameter");
                }
            }
        }

        End(p);
        var hadSelection = _sel is not null;
        Unselect();
        StopWatching();
        if (hadSelection && _qresync)
        {
            _w.Line("* OK [CLOSED] Previous mailbox closed");
        }

        var f = await FindFolderAsync(name, ct) ?? throw new ImapNoException("No such mailbox", "NONEXISTENT");
        var sel = new Selected(f, readOnly);
        // Its share of the rows selected folders hold, before they are read (BUG-308).
        var count = (await WithStoreAsync(s => s.ImapStatusAsync(_access!, f.LabelId, ct))).Messages;
        var share = options.SelectedRows.TryTake(_login!.UserId, count)
                    ?? throw new ImapNoException("Too many messages are selected at once: close a folder or try again later", "LIMIT");
        IReadOnlyList<MailStore.ImapMessageRow> rows;
        MailStore.ImapFolderStatus st;
        try
        {
            // The status first: with a modseq newer than the list, a message or flag that came between the two was never told (RefreshAsync).
            (st, rows) = await WithStoreAsync(async s => (await s.ImapStatusAsync(_access!, f.LabelId, ct), await s.ImapListAsync(_access!, f.LabelId, ct)));
        }
        catch
        {
            share.Dispose();
            throw;
        }

        _selShare = share;
        sel.Rows = rows.ToList();
        sel.UidValidity = st.UidValidity;
        sel.UidNext = rows.Count == 0 ? st.UidNext : Math.Max(st.UidNext, rows[^1].Uid + 1);
        sel.Modseq = st.HighestModseq;
        ObserveFolder(f.LabelId, sel.Rows.Count == 0 ? 0 : sel.Rows[^1].Uid);
        var seenUpTo = RecentSeen[f.LabelId];
        foreach (var r in sel.Rows.Where(r => r.Uid > seenUpTo))
        {
            sel.Recent.Add(r.Uid);
        }

        if (!readOnly && sel.Rows.Count > 0)
        {
            RecentSeen.AddOrUpdate(f.LabelId, sel.Rows[^1].Uid, (_, old) => Math.Max(old, sel.Rows[^1].Uid));
        }

        foreach (var k in sel.Rows.SelectMany(r => r.Keywords).Where(ImapFlags.IsKeyword))
        {
            sel.Keywords.Add(k);
        }

        _sel = sel;
        _saved = []; // "$" belongs to the selected folder (RFC 5182 2.1)
        WriteFlagsLines();
        _w.Line("* " + sel.Rows.Count + " EXISTS");
        _w.Line("* " + sel.Recent.Count + " RECENT");
        var firstUnseen = sel.Rows.FindIndex(r => !r.Seen);
        if (firstUnseen >= 0)
        {
            _w.Line($"* OK [UNSEEN {firstUnseen + 1}] First unseen");
        }

        _w.Line($"* OK [UIDVALIDITY {sel.UidValidity}] UIDs valid");
        _w.Line($"* OK [UIDNEXT {sel.UidNext}] Predicted next UID");
        _w.Line($"* OK [HIGHESTMODSEQ {sel.Modseq}] Highest");

        if (qValidity == sel.UidValidity && qModseq is { } since)
        {
            // RFC 7162 3.2.5: what disappeared and what changed since the client's last state.
            var removed = await WithStoreAsync(s => s.ImapVanishedAsync(_access!, f.LabelId, since, ct));
            var max = sel.Rows.Count == 0 ? 0 : sel.Rows[^1].Uid;
            var vanished = VanishedRanges(removed, sel.Rows, sel.UidNext - 1, qKnown, max);
            if (vanished.Count > 0)
            {
                _w.Line("* VANISHED (EARLIER) " + RangeSet(vanished));
            }

            for (var i = 0; i < sel.Rows.Count; i++)
            {
                if (sel.Rows[i].Modseq > since)
                {
                    _w.Line($"* {i + 1} FETCH (UID {sel.Rows[i].Uid} FLAGS ({Flags(sel.Rows[i])}) MODSEQ ({sel.Rows[i].Modseq}))");
                }
            }
        }

        registry.Watch(this, _access!.MailboxId);
        Ok(tag, readOnly ? "[READ-ONLY] EXAMINE completed" : "[READ-WRITE] SELECT completed");
    }

    /// <summary>
    /// Tells the client what changed in the selected folder since it last looked (other clients, the web, new mail):
    /// EXPUNGE (or VANISHED with QRESYNC), EXISTS, FETCH FLAGS. EXPUNGE is only sent where RFC 3501 7.4.1 allows it.
    /// </summary>
    private async Task RefreshAsync(bool allowExpunge, CancellationToken ct)
    {
        if (_sel is null)
        {
            return;
        }

        var highest = await WithStoreAsync(s => s.HighestModseqAsync(_access!, ct));
        if (highest == _sel.Modseq)
        {
            await UpdateLiveAsync(highest, ct);
            return;
        }

        var fresh = await WithStoreAsync(s => s.ImapListAsync(_access!, _sel.Folder.LabelId, ct));
        var freshByUid = fresh.ToDictionary(r => r.Uid);
        var rows = _sel.Rows;
        if (allowExpunge)
        {
            LiveExpunged(freshByUid);
            var gone = new List<uint>();
            for (var i = rows.Count - 1; i >= 0; i--)
            {
                if (!freshByUid.ContainsKey(rows[i].Uid))
                {
                    if (_qresync)
                    {
                        gone.Add((uint)rows[i].Uid);
                    }
                    else
                    {
                        _w.Line($"* {i + 1} EXPUNGE");
                    }

                    rows.RemoveAt(i);
                }
            }

            if (gone.Count > 0)
            {
                _w.Line("* VANISHED " + ImapArgs.UidSet(gone));
            }
        }

        AnnounceKeywords(fresh);
        for (var i = 0; i < rows.Count; i++)
        {
            if (freshByUid.TryGetValue(rows[i].Uid, out var f) && (f.Modseq != rows[i].Modseq || FlagsOf(f) != FlagsOf(rows[i])))
            {
                rows[i] = f;
                _w.Line($"* {i + 1} FETCH (UID {f.Uid} FLAGS ({Flags(f)}){(_condstore ? $" MODSEQ ({f.Modseq})" : "")})");
            }
        }

        var lastUid = rows.Count == 0 ? 0 : rows[^1].Uid;
        var added = fresh.Where(r => r.Uid > lastUid).ToList();
        if (added.Count > 0)
        {
            if (!_sel.ReadOnly)
            {
                // New mail is \Recent for the first session that learns about it.
                var seenUpTo = RecentSeen.GetOrAdd(_sel.Folder.LabelId, lastUid);
                foreach (var r in added.Where(r => r.Uid > seenUpTo))
                {
                    _sel.Recent.Add(r.Uid);
                }

                RecentSeen.AddOrUpdate(_sel.Folder.LabelId, added[^1].Uid, (_, old) => Math.Max(old, added[^1].Uid));
            }

            rows.AddRange(added);
            _w.Line("* " + rows.Count + " EXISTS");
            _w.Line("* " + _sel.Recent.Count(u => freshByUid.ContainsKey(u)) + " RECENT");
        }

        var held = !allowExpunge && rows.Count != fresh.Count;
        _sel.Modseq = held ? _sel.Modseq : highest;
        if (_qresync && (held || _sel.ExpungeHeld))
        {
            // RFC 7162 3.2: newer mod-sequences were just told but not the expunge. A client that lost its connection now would come
            // back with those and never hear of the expunge: tell it which one is complete, and the new one once it is.
            _w.Line($"* OK [HIGHESTMODSEQ {_sel.Modseq}] {(held ? "Expunges are still to be told" : "Highest")}");
            _sel.ExpungeHeld = held;
        }

        await UpdateLiveAsync(highest, ct);
    }

    /// <summary>Flags of a row of the selected folder, with this session's \Recent.</summary>
    private string Flags(ImapMessageRow r)
    {
        var f = FlagsOf(r);
        return _sel is not null && _sel.Recent.Contains(r.Uid) ? (f.Length == 0 ? "\\Recent" : "\\Recent " + f) : f;
    }

    private void WriteFlagsLines()
    {
        var kws = string.Concat(_sel!.Keywords.Select(k => " " + k));
        _w.Line("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft $Forwarded" + kws + ")");
        _w.Line(_sel.ReadOnly ? "* OK [PERMANENTFLAGS ()] Read-only"
            : "* OK [PERMANENTFLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft $Forwarded" + kws + " \\*)] Flags permitted");
    }

    /// <summary>Announces keywords not yet in FLAGS before a response uses them.</summary>
    private void AnnounceKeywords(IEnumerable<ImapMessageRow> rows)
    {
        var added = false;
        foreach (var k in rows.SelectMany(r => r.Keywords).Where(ImapFlags.IsKeyword))
        {
            added |= _sel!.Keywords.Add(k);
        }

        if (added)
        {
            WriteFlagsLines();
        }
    }

    internal static string FlagsOf(ImapMessageRow r)
    {
        var f = new List<string>();
        if (r.Seen)
        {
            f.Add("\\Seen");
        }

        if (r.Answered)
        {
            f.Add("\\Answered");
        }

        if (r.Flagged)
        {
            f.Add("\\Flagged");
        }

        if (r.Draft)
        {
            f.Add("\\Draft");
        }

        if (r.Deleted)
        {
            f.Add("\\Deleted");
        }

        if (r.Forwarded)
        {
            f.Add("$Forwarded");
        }

        f.AddRange(r.Keywords.Where(ImapFlags.IsKeyword)); // one stored before BUG-181 is not written out
        return string.Join(' ', f);
    }

    // ---- CREATE / DELETE / RENAME: user labels ----

    private async Task CreateAsync(string tag, ImapParser p, CancellationToken ct)
    {
        var name = MailboxName(p).TrimEnd('/');
        End(p);
        if (name.Length == 0 || name.Split('/').Any(s => s.Trim().Length == 0))
        {
            throw new ImapNoException("Invalid mailbox name", "CANNOT");
        }

        var folders = await FoldersAsync(ct);
        if (folders.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ImapNoException("Mailbox already exists", "ALREADYEXISTS");
        }

        Guid? parent = null;
        var path = "";
        foreach (var part in name.Split('/'))
        {
            path = path.Length == 0 ? part : path + "/" + part;
            var existing = folders.FirstOrDefault(f => f.SystemKey is null && f.Name == path);
            if (existing is not null)
            {
                parent = existing.LabelId;
                continue;
            }

            var p2 = parent;
            try
            {
                parent = await WithStoreAsync(s => s.CreateLabelAsync(_access!, part, p2, null, null, ct));
            }
            catch (LabelLimitException)
            {
                throw new ImapNoException("Too many mailboxes, or nested too deep", "LIMIT"); // RFC 5530
            }

            ObserveFolder(parent.Value, 0);
            var created = parent.Value;

            // CREATE does not subscribe (RFC 3501 6.3.3), but a name still subscribed from a deleted folder is that folder's again.
            var keep = path;
            var wasSubscribed = await WithStoreAsync(s => s.RemoveOrphanSubscriptionAsync(_access!, keep, ct));
            await WithStoreAsync(s => s.SetSubscribedAsync(_access!, created, wasSubscribed, ct));
        }

        Ok(tag, "CREATE completed");
    }

    private async Task DeleteAsync(string tag, ImapParser p, CancellationToken ct)
    {
        var name = MailboxName(p);
        End(p);
        var f = await FindFolderAsync(name, ct) ?? throw new ImapNoException("No such mailbox", "NONEXISTENT");
        if (f.SystemKey is not null)
        {
            throw new ImapNoException("System folders cannot be deleted", "CANNOT");
        }

        if (_sel?.Folder.LabelId == f.LabelId)
        {
            Unselect();
            StopWatching();
        }

        // Like Gmail: deleting a label keeps the messages (they stay in their other folders / All Mail). The folder's sub-folders
        // go with it; the subscribed names among them stay subscribed (RFC 3501 6.3.6), listed as \NonExistent.
        var subscribed = (await FoldersAsync(ct)).Where(x => x.SystemKey is null && x.Subscribed
            && (x.Name == f.Name || x.Name.StartsWith(f.Name + "/", StringComparison.Ordinal))).Select(x => x.Name).ToList();
        await WithStoreAsync(s => s.DeleteLabelAsync(_access!, f.LabelId, ct));
        if (subscribed.Count > 0)
        {
            await WithStoreAsync(s => s.AddOrphanSubscriptionsAsync(_access!, subscribed, ct));
        }
        Ok(tag, "DELETE completed");
    }

    private async Task RenameAsync(string tag, ImapParser p, CancellationToken ct)
    {
        var from = MailboxName(p);
        var to = MailboxName(p).TrimEnd('/');
        End(p);
        var f = await FindFolderAsync(from, ct) ?? throw new ImapNoException("No such mailbox", "NONEXISTENT");
        if (f.SystemKey is not null)
        {
            throw new ImapNoException("System folders cannot be renamed", "CANNOT");
        }

        var oldParent = from.Contains('/', StringComparison.Ordinal) ? from[..from.LastIndexOf('/')] : "";
        var newParent = to.Contains('/', StringComparison.Ordinal) ? to[..to.LastIndexOf('/')] : "";
        if (oldParent != newParent)
        {
            throw new ImapNoException("Moving a folder to another parent is not supported; rename within its parent", "CANNOT");
        }

        if (await FindFolderAsync(to, ct) is not null)
        {
            throw new ImapNoException("Mailbox already exists", "ALREADYEXISTS");
        }

        var leaf = to[(to.LastIndexOf('/') + 1)..];
        await WithStoreAsync(async s =>
        {
            var label = (await s.GetLabelsAsync(_access!, ct)).First(l => l.Id == f.LabelId);
            await s.UpdateLabelAsync(_access!, f.LabelId, leaf, label.ColorBg, label.ColorText, ct: ct);
        });
        Ok(tag, "RENAME completed");
    }

    // ---- APPEND (RFC 3501 6.3.11, UIDPLUS APPENDUID) ----

    private async Task AppendAsync(string tag, ImapParser p, CancellationToken ct)
    {
        // MULTIAPPEND (RFC 3502): several messages in one command, all or none. CATENATE (RFC 4469): a message made of text parts
        // and IMAP URLs of parts of messages already here.
        var name = MailboxName(p);
        var messages = new List<(List<string> Flags, DateTimeOffset? Date, List<ImapValue> Parts)>();
        while (true)
        {
            p.SkipSpaces();
            if (messages.Count > 0 && p.AtEnd)
            {
                break;
            }

            var flags = new List<string>();
            DateTimeOffset? date = null;
            if (p.Peek() == '(')
            {
                flags.AddRange(p.ReadValue(stopAtBracket: false).AsList().Select(v => v is ImapNil ? "NIL" : v.AsText() ?? ""));
                if (flags.Any(f => f.StartsWith('\\') ? f.Equals("\\Recent", StringComparison.OrdinalIgnoreCase) : !ImapFlags.IsKeyword(f))
                    || flags.Count > ImapFlags.MaxKeywordsPerMessage)
                {
                    throw new ImapBadException("Invalid flag"); // keywords go back out unquoted (BUG-181)
                }

                p.SkipSpaces();
            }

            if (p.Peek() == '"')
            {
                var text = AString(p);
                date = ImapArgs.TryParseInternalDate(text, out var d) ? d : throw new ImapBadException("Invalid date-time");
                p.SkipSpaces();
            }

            var data = p.ReadValue(stopAtBracket: false);
            if (data is ImapString { IsLiteral: true })
            {
                messages.Add((flags, date, [data]));
                continue;
            }

            if (!string.Equals(data.AsText(), "CATENATE", StringComparison.OrdinalIgnoreCase))
            {
                throw new ImapBadException("Message literal expected");
            }

            p.SkipSpaces();
            if (p.Peek() != '(')
            {
                throw new ImapBadException("CATENATE needs a list of parts");
            }

            var cat = p.ReadValue(stopAtBracket: false).AsList();
            var parts = new List<ImapValue>();
            for (var i = 0; i + 1 < cat.Count; i += 2)
            {
                var kind = cat[i].AsText()?.ToUpperInvariant();
                parts.Add(kind switch
                {
                    "TEXT" when cat[i + 1] is ImapString { IsLiteral: true } => cat[i + 1],
                    "URL" when cat[i + 1] is ImapString { IsLiteral: false } => cat[i + 1],
                    _ => throw new ImapBadException("CATENATE part must be TEXT literal or URL string"),
                });
            }

            if (parts.Count == 0 || cat.Count % 2 != 0)
            {
                throw new ImapBadException("Invalid CATENATE list");
            }

            messages.Add((flags, date, parts));
        }

        var f = await FindFolderAsync(name, ct) ?? throw new ImapNoException("No such mailbox", "TRYCREATE");
        ObserveFolder(f.LabelId, (await WithStoreAsync(s => s.ImapStatusAsync(_access!, f.LabelId, ct))).UidNext - 1);
        var uids = new List<long>();
        var added = new List<Guid>();
        long validity = 0;
        // The command is put together in memory: at most one message's size in all (CATENATE URLs included), within the process's
        // budget for large messages (three copies: put together, without NUL, parsed). Unbounded, URLs to one big message or four
        // 50 MB literals ran the container out of memory, which ended every IMAP session (BUG-271). RFC 4469 / 7889: NO [TOOBIG].
        var literalBytes = messages.Sum(m => m.Parts.Sum(x => x is ImapString { IsLiteral: true } l ? l.Length : 0));
        if (literalBytes > options.MaxAppendBytes)
        {
            throw new ImapNoException("Message too big", "TOOBIG");
        }

        var urls = messages.Any(m => m.Parts.Any(x => x is not ImapString { IsLiteral: true }));
        using var memory = await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(3 * (urls ? options.MaxAppendBytes : literalBytes), ct);

        // Every message is put together first: a bad URL adds nothing (RFC 4469 5).
        var raws = new List<byte[]>();
        long assembled = 0;
        foreach (var (_, _, parts) in messages)
        {
            using var whole = new MemoryStream();
            foreach (var part in parts)
            {
                if (part is ImapString { IsLiteral: true } literal)
                {
                    await using var content = literal.OpenRead();
                    await content.CopyToAsync(whole, ct);
                    assembled += literal.Length;
                }
                else
                {
                    var data = await ResolveUrlAsync(part.AsText()!, ct);
                    assembled += data.Length;
                    if (assembled > options.MaxAppendBytes)
                    {
                        throw new ImapNoException("Message too big", "TOOBIG");
                    }

                    whole.Write(data);
                }
            }

            raws.Add(whole.ToArray());
        }

        // The quota counts for mail programs too (BUG-220): RFC 9208 OVERQUOTA.
        var adding = raws.Sum(r => (long)r.Length);
        if (await WithStoreAsync(s => s.WouldExceedQuotaAsync(_access!, adding, ct)))
        {
            throw new ImapNoException("Mailbox is full", "OVERQUOTA");
        }

        // Dangerous content (BUG-266): APPEND is a way in without the MX, and a shared mailbox's other members read what it adds.
        // A malicious file refuses the command (nothing is added, RFC 5530 CANNOT); the other parts keep their scan status.
        var scanner = services.GetRequiredService<BlueMail.Scanner.IFileScanner>();
        var statuses = new List<IReadOnlyDictionary<string, VirusStatus>>();
        foreach (var r in raws)
        {
            var clean = WithoutNul(r);
            var scan = await BlueMail.Application.Scanning.MessageScan.ScanAsync(scanner, MimeMessage.Parse(clean), clean, ct);
            if (scan.Malicious is { } finding)
            {
                throw new ImapNoException("Message contains dangerous content (" + finding.Code + ")", "CANNOT");
            }

            statuses.Add(scan.Statuses);
        }

        try
        {
            for (var n = 0; n < messages.Count; n++)
            {
                var (flags, date, _) = messages[n];
                var (uid, v, newId) = await AppendOneAsync(f, flags, date, raws[n], statuses[n], ct);
                uids.Add(uid);
                validity = v;
                if (newId is { } id)
                {
                    added.Add(id);
                }
            }
        }
        catch when (added.Count > 0)
        {
            // All or none: the messages this command already added go again.
            await WithStoreAsync(s => s.ApplyAsync(_access!, added, new MessageChange { Expunge = true }, CancellationToken.None));
            throw;
        }

        if (_sel?.Folder.LabelId == f.LabelId)
        {
            await RefreshAsync(allowExpunge: false, ct);
        }

        var set = string.Join(',', uids.Select(u => u.ToString(CultureInfo.InvariantCulture)));
        Ok(tag, $"[APPENDUID {validity} {set}] APPEND completed");
    }

    /// <summary>
    /// The bytes a CATENATE URL names (RFC 4469): a URL of this mailbox, or a URLAUTH-authorized one read as URLFETCH reads it.
    /// Anything else, or anything that is not there, is NO [BADURL url].
    /// </summary>
    private async Task<byte[]> ResolveUrlAsync(string url, CancellationToken ct)
    {
        var parsed = ImapUrl.TryParse(url);
        byte[]? data = null;
        if (parsed is { Token: not null })
        {
            data = await UrlFetchAsync(parsed, ct);
        }
        else if (parsed is { Access: null } && await UrlFolderAsync(_access!, parsed, ct) is { } folder)
        {
            data = await ReadUrlAsync(_access!, folder, parsed, ct);
        }

        return data ?? throw new ImapNoException("Bad URL", "BADURL " + url);
    }

    /// <summary>
    /// A message APPENDed as literal8 may hold NUL, which BODY[] must never send (RFC 3516 4.3, RFC 3501 4.3): every part whose body
    /// holds NUL is stored base64-encoded instead. BINARY[] still gives the original bytes.
    /// </summary>
    internal static byte[] WithoutNul(byte[] raw)
    {
        if (!raw.AsSpan().Contains((byte)0))
        {
            return raw;
        }

        var parts = MimeMessage.Parse(raw).Root.Walk()
            .Where(e => e.IsLeaf && raw.AsSpan((int)e.BodyOffset, (int)e.BodyLength).Contains((byte)0))
            .OrderByDescending(e => e.HeaderOffset)
            .ToList();
        byte[] result = [.. raw];
        foreach (var e in parts)
        {
            var header = Encoding.Latin1.GetString(result, (int)e.HeaderOffset, (int)(e.BodyOffset - e.HeaderOffset));
            header = Regex.Replace(header, @"^Content-Transfer-Encoding:[^\n]*\n(?:[ \t][^\n]*\n)*", "",
                RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeSpan.FromSeconds(1));
            // The part may have no header, or no empty line after it (a message of one NUL ended the connection, BUG-1039).
            var eol = header.Length == 0 || header.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            header = header == eol ? "" : header.EndsWith(eol + eol, StringComparison.Ordinal) ? header[..^eol.Length]
                : header.Length == 0 || header.EndsWith(eol, StringComparison.Ordinal) ? header : header + eol;
            header += "Content-Transfer-Encoding: base64" + eol + eol;
            var decoded = TransferDecoding.Decode(result.AsSpan((int)e.BodyOffset, (int)e.BodyLength), e.TransferEncoding);
            var body = TransferDecoding.EncodeBase64Lines(decoded);
            result = [.. result.AsSpan(0, (int)e.HeaderOffset), .. Encoding.Latin1.GetBytes(header), .. Encoding.ASCII.GetBytes(body),
                .. result.AsSpan((int)e.BodyEndOffset)];
        }

        // Left are those in headers and between parts: no text has them.
        result.AsSpan().Replace((byte)0, (byte)' ');
        return result;
    }

    /// <summary>Adds one message to the folder; returns its UID, the UIDVALIDITY, and the new message's id (null for Sent's existing copy).</summary>
    private IReadOnlySet<string>? _ownAddresses;

    private async Task<IReadOnlySet<string>> OwnAddressesAsync(CancellationToken ct)
    {
        if (_ownAddresses is null)
        {
            await using var scope = services.CreateAsyncScope();
            _ownAddresses = await BlueMail.Application.Features.Mail.MailboxIdentity.OwnAddressesAsync(
                scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>(), _access!, ct);
        }

        return _ownAddresses;
    }

    private async Task<(long Uid, long Validity, Guid? NewId)> AppendOneAsync(Folder f, List<string> flags, DateTimeOffset? date, byte[] raw,
        IReadOnlyDictionary<string, VirusStatus> statuses, CancellationToken ct)
    {
        raw = WithoutNul(raw);
        var parsed = MimeMessage.Parse(raw);
        return await WithStoreAsync(async s =>
        {
            // A mail program that sent through SMTP submission also APPENDs to Sent: same Message-ID, no second copy. Only in Sent:
            // anywhere else APPEND adds a message even when one with that Message-ID is there (RFC 3501 6.3.11; BUG-141).
            var ms = new MemoryStream(raw, writable: false);
            var facts = MessageFacts.Extract(parsed, ms);
            ms.Position = 0;
            var toSent = f.SystemKey == SystemLabels.Sent;
            var existing = toSent && parsed.MessageId is { } mid ? await s.ImapFindByMessageIdAsync(_access!, f.LabelId, mid, ct) : null;
            if (existing is null && toSent && facts.Date is { } sent)
            {
                // Outlook's copy for Sent carries a new Message-ID (BUG-080): recognise it by its contents instead.
                existing = await s.ImapFindSentTwinAsync(_access!, f.LabelId, facts.From?.Address, facts.Subject, sent,
                    facts.To.Concat(facts.Cc).Select(a => a.Address).ToList(), ct);
            }

            if (existing is { } twin)
            {
                var u = (await s.ImapUidsOfAsync(_access!, f.LabelId, [twin], ct))[twin];
                return (u, (await s.ImapStatusAsync(_access!, f.LabelId, ct)).UidValidity, (Guid?)null);
            }

            var system = new List<string>();
            var extra = new List<Guid>();
            if (f.SystemKey is { } key)
            {
                system.Add(key);
            }
            else
            {
                extra.Add(f.LabelId);
            }

            var has = (string flag) => flags.Any(x => x.Equals(flag, StringComparison.OrdinalIgnoreCase));
            if (has("\\Flagged") && !system.Contains(SystemLabels.Starred))
            {
                system.Add(SystemLabels.Starred);
            }

            // A From that is not this mailbox's own proves nothing (BUG-269): with no results it would pass for mail from inside (no
            // "external" banner, a meeting change taken from it), e.g. a forged colleague in a shared mailbox others read.
            var authResults = facts.From?.Address is { } fromAddress && (await OwnAddressesAsync(ct)).Contains(fromAddress) ? null : "{}";
            var delivered = await s.DeliverAsync(new DeliveryRequest(_access!.TenantId, ms, facts,
                [
                    new MailboxDelivery(_access.MailboxId, system, Seen: has("\\Seen"), ExtraLabelIds: extra, Draft: has("\\Draft"))
                    {
                        Answered = has("\\Answered"), Forwarded = has("$Forwarded"),
                        Keywords = flags.Where(x => !x.StartsWith('\\') && !x.Equals("$Forwarded", StringComparison.OrdinalIgnoreCase)).ToList(),
                    },
                ], date ?? DateTimeOffset.UtcNow, authResults, AttachmentStatus: statuses), ct);
            var id = delivered[0].MessageId;
            return ((await s.ImapUidsOfAsync(_access, f.LabelId, [id], ct))[id], (await s.ImapStatusAsync(_access, f.LabelId, ct)).UidValidity, (Guid?)id);
        });
    }

    // ---- IDLE (RFC 2177) ----

    private async Task IdleAsync(string tag, CancellationToken ct)
    {
        _w.Line("+ idling");
        await _w.FlushAsync(ct);
        using var idleEnd = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idleEnd.CancelAfter(options.IdleTimeout);
        // Cancelled (not only disposed) on the way out: a still-pending wait on _mailboxChanged would otherwise stay
        // queued on the semaphore and swallow the next change signal, so the next IDLE would miss new mail.
        using var stopWaiting = new CancelOnExit(idleEnd);
        var done = _reader.ReadLineAsync(null, idleEnd.Token);
        while (true)
        {
            var changed = _mailboxChanged.WaitAsync(idleEnd.Token);
            var finished = await Task.WhenAny(done, changed);
            if (finished == done)
            {
                using var line = await done;
                if (line is null)
                {
                    throw new IOException("Connection closed during IDLE");
                }

                var text = Encoding.ASCII.GetString(line.Text[0]).Trim();
                if (!text.Equals("DONE", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ImapBadException("Expected DONE");
                }

                await RefreshAsync(allowExpunge: true, ct);
                Ok(tag, "IDLE terminated");
                return;
            }

            if (changed.IsCanceled || changed.IsFaulted)
            {
                // IDLE limit reached (RFC 2177: re-issue at least every 29 minutes); the server logs the client out.
                throw new OperationCanceledException();
            }

            if (_revoked)
            {
                throw new IOException("revoked");
            }

            await RefreshAsync(allowExpunge: true, ct);
            await _w.FlushAsync(ct);
        }
    }
}

internal readonly struct CancelOnExit(CancellationTokenSource source) : IDisposable
{
    public void Dispose() => source.Cancel();
}
