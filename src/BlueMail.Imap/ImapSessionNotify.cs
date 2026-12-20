using System.Globalization;
using BlueMail.Domain.Mail;
using BlueMail.MailStore;
using BlueMail.Protocols.Imap;

namespace BlueMail.Imap;

/// <summary>
/// NOTIFY (RFC 5465): after NOTIFY SET the server tells the client about changes without being asked, between commands as
/// during IDLE. The selected folder gets the usual EXISTS/EXPUNGE/FETCH (plus FETCH data for new messages when asked for);
/// other folders get STATUS; created/deleted folders and subscription changes get LIST.
/// </summary>
internal sealed partial class ImapSession
{
    private sealed record NotifyGroup(string Filter, List<string> Names, HashSet<string> Events, List<FetchItem>? NewItems);

    private static readonly string[] NotifyEvents = ["MessageNew", "MessageExpunge", "FlagChange", "MailboxName", "SubscriptionChange"];

    private List<NotifyGroup>? _notify;
    private Dictionary<Guid, ImapFolderStatus> _notifyStatus = [];
    private Dictionary<Guid, (string Name, bool Subscribed, bool Inbox)> _notifyFolders = [];

    /// <summary>Stops change signals for this session unless NOTIFY still wants them.</summary>
    /// <summary>No folder selected any more: its rows and their share of the budget are given back (BUG-308).</summary>
    private void Unselect()
    {
        _sel = null;
        _selShare?.Dispose();
        _selShare = null;
    }

    private void StopWatching()
    {
        if (_notify is null)
        {
            registry.Unwatch(this);
        }
    }

    private async Task NotifyAsync(string tag, ImapParser p, CancellationToken ct)
    {
        p.SkipSpaces();
        var values = p.ReadAll();
        var verb = values.Count > 0 ? (values[0].AsText() ?? "").ToUpperInvariant() : "";
        if (verb == "NONE" && values.Count == 1)
        {
            _notify = null;
            if (_sel is null)
            {
                registry.Unwatch(this);
            }

            Ok(tag, "NOTIFY completed");
            return;
        }

        if (verb != "SET")
        {
            throw new ImapBadException("NOTIFY SET or NOTIFY NONE");
        }

        var i = 1;
        var status = i < values.Count && values[i] is ImapAtom s && s.Is("STATUS");
        i += status ? 1 : 0;
        var groups = new List<NotifyGroup>();
        for (; i < values.Count; i++)
        {
            groups.Add(values[i] is ImapList g ? ParseNotifyGroup(g) : throw new ImapBadException("Event group expected"));
        }

        if (groups.Count == 0)
        {
            throw new ImapBadException("NOTIFY SET needs an event group");
        }

        _notify = groups;
        registry.Watch(this, _access!.MailboxId);
        var folders = await FoldersAsync(ct);
        _notifyFolders = folders.ToDictionary(f => f.LabelId, f => (f.Name, f.Subscribed, f.SystemKey == SystemLabels.Inbox));
        _notifyStatus = [];
        foreach (var f in folders.Where(f => _sel?.Folder.LabelId != f.LabelId))
        {
            if (GroupFor(f.Name, f.Subscribed, f.SystemKey == SystemLabels.Inbox, selected: false) is { } g && WantsStatus(g))
            {
                var st = await WithStoreAsync(x => x.ImapStatusAsync(_access!, f.LabelId, ct));
                _notifyStatus[f.LabelId] = st;
                if (status)
                {
                    WriteNotifyStatus(f.Wire, st, g); // STATUS: tell the client where each folder stands now (RFC 5465 3)
                }
            }
        }

        Ok(tag, "NOTIFY completed");
    }

    private static NotifyGroup ParseNotifyGroup(ImapList group)
    {
        var items = group.Items;
        if (items.Count < 2)
        {
            throw new ImapBadException("Invalid event group");
        }

        var filter = (items[0].AsText() ?? "").ToUpperInvariant();
        var k = 1;
        var names = new List<string>();
        switch (filter)
        {
            case "SELECTED" or "SELECTED-DELAYED" or "INBOXES" or "PERSONAL" or "SUBSCRIBED":
                break;
            case "SUBTREE" or "MAILBOXES":
                var target = items[k++];
                foreach (var n in target is ImapList l ? l.Items : [target])
                {
                    var name = ModifiedUtf7.Decode(n.AsText() ?? throw new ImapBadException("Mailbox name expected"));
                    names.Add(name.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : name);
                }

                break;
            default:
                throw new ImapBadException("Unknown NOTIFY filter " + filter);
        }

        if (k != items.Count - 1)
        {
            throw new ImapBadException("Invalid event group");
        }

        var events = new HashSet<string>(StringComparer.Ordinal);
        List<FetchItem>? newItems = null;
        if (items[k] is ImapList list)
        {
            for (var e = 0; e < list.Items.Count; e++)
            {
                var text = list.Items[e].AsText() ?? throw new ImapBadException("Event expected");
                var known = NotifyEvents.FirstOrDefault(n => n.Equals(text, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ImapNoException("Event not supported", "BADEVENT (" + string.Join(' ', NotifyEvents) + ")");
                events.Add(known);
                if (known == "MessageNew" && e + 1 < list.Items.Count && list.Items[e + 1] is ImapList fetch)
                {
                    if (filter is not ("SELECTED" or "SELECTED-DELAYED"))
                    {
                        throw new ImapBadException("FETCH attributes only for the selected folder");
                    }

                    newItems = ParseFetchItems(fetch);
                    e++;
                }
            }
        }
        else if (!(items[k].AsText() ?? "").Equals("NONE", StringComparison.OrdinalIgnoreCase))
        {
            throw new ImapBadException("Events or NONE expected");
        }

        // MessageNew and MessageExpunge go together, and FlagChange needs both (RFC 5465 5).
        if (events.Contains("MessageNew") != events.Contains("MessageExpunge") || (events.Contains("FlagChange") && !events.Contains("MessageNew")))
        {
            throw new ImapBadException("MessageNew and MessageExpunge go together; FlagChange needs both");
        }

        return new NotifyGroup(filter, names, events, newItems);
    }

    /// <summary>The first event group whose filter matches the folder (RFC 5465 6).</summary>
    private NotifyGroup? GroupFor(string name, bool subscribed, bool inbox, bool selected) =>
        _notify?.FirstOrDefault(g => g.Filter switch
        {
            "SELECTED" or "SELECTED-DELAYED" => selected,
            "INBOXES" => inbox,
            "PERSONAL" => true,
            "SUBSCRIBED" => subscribed,
            "SUBTREE" => g.Names.Any(n => (inbox && n == "INBOX") || name == n || name.StartsWith(n + "/", StringComparison.Ordinal)),
            _ => g.Names.Any(n => inbox ? n == "INBOX" : name == n),
        });

    private static bool WantsStatus(NotifyGroup g) => g.Events.Contains("MessageNew") || g.Events.Contains("FlagChange");

    private void WriteNotifyStatus(string wire, ImapFolderStatus st, NotifyGroup g)
    {
        var parts = $"MESSAGES {st.Messages} UIDNEXT {st.UidNext} UIDVALIDITY {st.UidValidity}";
        if (g.Events.Contains("FlagChange"))
        {
            parts += " HIGHESTMODSEQ " + st.HighestModseq.ToString(CultureInfo.InvariantCulture);
        }

        _w.Raw("* STATUS ").Str(wire).Raw(" (" + parts + ")\r\n");
    }

    /// <summary>Waits for the next command; with NOTIFY on, tells the client about changes while it waits.</summary>
    private async Task<ImapLine?> ReadCommandAsync(CancellationToken timeout, CancellationToken ct)
    {
        var reading = _reader.ReadLineAsync(BeforeLiteralAsync, timeout);
        while (_notify is not null && !reading.IsCompleted)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout);
            Task changed;
            using (new CancelOnExit(stop))
            {
                changed = _mailboxChanged.WaitAsync(stop.Token);
                if (await Task.WhenAny(reading, changed) != changed || !changed.IsCompletedSuccessfully)
                {
                    break;
                }
            }

            if (_revoked)
            {
                break;
            }

            await NotifyPushAsync(ct);
            await _w.FlushAsync(ct);
        }

        return await reading;
    }

    private async Task NotifyPushAsync(CancellationToken ct)
    {
        if (_sel is not null && GroupFor(_sel.Folder.Name, _sel.Folder.Subscribed, _sel.Folder.SystemKey == SystemLabels.Inbox, selected: true) is { } sg
            && sg.Events.Count > 0)
        {
            var lastUid = _sel.Rows.Count == 0 ? 0 : _sel.Rows[^1].Uid;
            await RefreshAsync(allowExpunge: sg.Filter != "SELECTED-DELAYED", ct);
            if (sg.NewItems is { Count: > 0 } items)
            {
                await WriteNewMessagesAsync(items, lastUid, ct);
            }
        }

        var folders = await FoldersAsync(ct);
        foreach (var f in folders.Where(f => _sel?.Folder.LabelId != f.LabelId))
        {
            if (GroupFor(f.Name, f.Subscribed, f.SystemKey == SystemLabels.Inbox, selected: false) is not { } g || !WantsStatus(g))
            {
                continue;
            }

            var st = await WithStoreAsync(x => x.ImapStatusAsync(_access!, f.LabelId, ct));
            if (_notifyStatus.TryGetValue(f.LabelId, out var old)
                && ((old.Messages != st.Messages || old.UidNext != st.UidNext || old.UidValidity != st.UidValidity)
                    || (g.Events.Contains("FlagChange") && old.HighestModseq != st.HighestModseq)))
            {
                WriteNotifyStatus(f.Wire, st, g);
            }

            _notifyStatus[f.LabelId] = st;
        }

        var now = folders.ToDictionary(f => f.LabelId, f => (f.Name, f.Subscribed, Inbox: f.SystemKey == SystemLabels.Inbox));
        foreach (var (id, was) in _notifyFolders)
        {
            if (!now.TryGetValue(id, out var cur))
            {
                if (GroupFor(was.Name, was.Subscribed, was.Inbox, false)?.Events.Contains("MailboxName") == true)
                {
                    _w.Raw("* LIST (\\NonExistent) \"/\" ").Str(ModifiedUtf7.Encode(was.Name)).Raw("\r\n");
                }
            }
            else if (cur.Name != was.Name && GroupFor(cur.Name, cur.Subscribed, cur.Inbox, false)?.Events.Contains("MailboxName") == true)
            {
                // A rename: the new name with the old one (RFC 5465 5.4).
                _w.Raw("* LIST () \"/\" ").Str(ModifiedUtf7.Encode(cur.Name)).Raw(" (\"OLDNAME\" (").Str(ModifiedUtf7.Encode(was.Name)).Raw("))\r\n");
            }
            else if (cur.Subscribed != was.Subscribed && GroupFor(cur.Name, cur.Subscribed, cur.Inbox, false)?.Events.Contains("SubscriptionChange") == true)
            {
                _w.Raw(cur.Subscribed ? "* LIST (\\Subscribed) \"/\" " : "* LIST () \"/\" ").Str(ModifiedUtf7.Encode(cur.Name)).Raw("\r\n");
            }
        }

        foreach (var cur in now.Where(kv => !_notifyFolders.ContainsKey(kv.Key)).Select(kv => kv.Value))
        {
            if (GroupFor(cur.Name, cur.Subscribed, cur.Inbox, false)?.Events.Contains("MailboxName") == true)
            {
                _w.Raw("* LIST () \"/\" ").Str(ModifiedUtf7.Encode(cur.Name)).Raw("\r\n");
            }
        }

        _notifyFolders = now;
    }

    /// <summary>MessageNew with FETCH attributes: the asked-for data of each message that arrived in the selected folder.</summary>
    private async Task WriteNewMessagesAsync(List<FetchItem> items, long afterUid, CancellationToken ct)
    {
        var needsBody = items.Any(i => i.Name is "ENVELOPE" or "BODY" or "BODYSTRUCTURE" or "RFC822" or "RFC822.HEADER" or "RFC822.TEXT" or "BINARY" or "BINARY.SIZE");
        for (var n = 0; n < _sel!.Rows.Count; n++)
        {
            var row = _sel.Rows[n];
            if (row.Uid <= afterUid)
            {
                continue;
            }

            // Between commands (no other share of this session is held): in the process's memory budget like FETCH (BUG-277).
            using var memory = needsBody ? await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(row.Size * 3, ct) : null;
            ImapMessageFormat? msg = null;
            if (needsBody)
            {
                using var ms = new MemoryStream();
                await WithStoreAsync(s => s.CopyRawAsync(_access!, row.MessageId, ms, ct));
                msg = new ImapMessageFormat(ms.ToArray());
            }

            _w.Raw($"* {n + 1} FETCH (");
            for (var k = 0; k < items.Count; k++)
            {
                _w.Raw(k == 0 ? "" : " ");
                WriteItem(items[k], row, msg);
            }

            _w.Raw(")\r\n");
        }
    }
}
