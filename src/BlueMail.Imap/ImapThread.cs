using System.Globalization;
using System.Text;

namespace BlueMail.Imap;

/// <summary>THREAD (RFC 5256 3 and 4): ORDEREDSUBJECT and REFERENCES, written as a thread-list.</summary>
internal static class ImapThread
{
    /// <summary>A message to thread: its sequence number (ties), the number to print, ids, subject, sent date (Date, else arrival).</summary>
    public sealed record Message(int Seq, long Number, string? MessageId, string? InReplyTo, IReadOnlyList<string> References, string Subject, DateTimeOffset Date);

    private sealed class Node
    {
        public Message? Msg;
        public Node? Parent;
        public List<Node> Children = [];
    }

    // ---- ORDEREDSUBJECT (RFC 5256 3) ----

    public static string OrderedSubject(IReadOnlyList<Message> messages)
    {
        var threads = messages
            .GroupBy(m => ImapSort.CaseMap(ImapSort.BaseSubject(m.Subject)), StringComparer.Ordinal)
            .Select(g => g.OrderBy(m => m.Date.UtcTicks).ThenBy(m => m.Seq).ToList())
            .OrderBy(g => g[0].Date.UtcTicks).ThenBy(g => g[0].Seq);
        var sb = new StringBuilder();
        foreach (var t in threads)
        {
            var root = new Node { Msg = t[0], Children = [.. t.Skip(1).Select(m => new Node { Msg = m })] };
            sb.Append('(');
            Members(sb, root);
            sb.Append(')');
        }

        return sb.ToString();
    }

    // ---- REFERENCES (RFC 5256 4) ----

    public static string References(IReadOnlyList<Message> messages)
    {
        var table = new Dictionary<string, Node>(StringComparer.Ordinal);
        var all = new List<Node>();
        Node Get(string id)
        {
            if (!table.TryGetValue(id, out var n))
            {
                table[id] = n = new Node();
                all.Add(n);
            }

            return n;
        }

        // (1) Link messages by Message-ID, References (else the first In-Reply-To).
        foreach (var m in messages.OrderBy(m => m.Seq))
        {
            Node node;
            if (!string.IsNullOrEmpty(m.MessageId) && (!table.TryGetValue(m.MessageId, out var known) || known.Msg is null))
            {
                node = Get(m.MessageId);
                node.Msg = m;
            }
            else
            {
                node = new Node { Msg = m }; // no Message-ID, or a duplicate one: a unique container
                all.Add(node);
            }

            IReadOnlyList<string> refs = m.References.Count > 0 ? m.References : string.IsNullOrEmpty(m.InReplyTo) ? [] : [m.InReplyTo];
            Node? prev = null;
            foreach (var r in refs.Where(r => !string.IsNullOrEmpty(r)))
            {
                var cur = Get(r);
                if (prev is not null && prev != cur && cur.Parent is null && !IsAncestor(cur, prev))
                {
                    Link(prev, cur);
                }

                prev = cur;
            }

            // The last reference is the parent; a parent found earlier is most likely wrong.
            if (node.Parent is not null)
            {
                node.Parent.Children.Remove(node);
                node.Parent = null;
            }

            if (prev is not null && prev != node && !IsAncestor(node, prev))
            {
                Link(prev, node);
            }
        }

        // (2)-(3) Root set, without empty dummies; a dummy's children move up unless that would put several of them at the root.
        var roots = Prune([.. all.Where(n => n.Parent is null)]);

        // (4) Top level by date; a dummy sorts by its first child.
        foreach (var r in roots.Where(r => r.Msg is null))
        {
            r.Children.Sort(ByDate);
        }

        roots.Sort(ByDate);

        // (5) Threads with the same base subject are gathered.
        var subjects = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var r in roots)
        {
            var key = Subject(r, out var reply);
            if (key.Length == 0)
            {
                continue;
            }

            if (!subjects.TryGetValue(key, out var old)
                || (old.Msg is not null && r.Msg is null)
                || (old.Msg is not null && r.Msg is not null && IsReply(old) && !reply))
            {
                subjects[key] = r;
            }
        }

        var removed = new HashSet<Node>();
        for (var k = 0; k < roots.Count; k++)
        {
            var r = roots[k];
            var key = Subject(r, out var reply);
            if (key.Length == 0 || !subjects.TryGetValue(key, out var t) || t == r)
            {
                continue;
            }

            if (t.Msg is null && r.Msg is null)
            {
                foreach (var c in r.Children)
                {
                    Link(t, c);
                }
            }
            else if (t.Msg is null)
            {
                Link(t, r);
            }
            else if (!IsReply(t) && reply)
            {
                Link(t, r);
            }
            else
            {
                var dummy = new Node();
                var at = roots.IndexOf(t);
                Link(dummy, t);
                Link(dummy, r);
                subjects[key] = dummy;
                if (at >= 0)
                {
                    roots[at] = dummy;
                }
            }

            removed.Add(r);
        }

        roots = [.. roots.Where(r => !removed.Contains(r))];

        // (6) Every set of siblings by date, the deepest first.
        SortTree(roots);
        var sb = new StringBuilder();
        foreach (var r in roots)
        {
            sb.Append('(');
            Members(sb, r);
            sb.Append(')');
        }

        return sb.ToString();
    }

    private static void Link(Node parent, Node child)
    {
        child.Parent?.Children.Remove(child);
        child.Parent = parent;
        parent.Children.Add(child);
    }

    /// <summary>Whether <paramref name="ancestor"/> is <paramref name="node"/> or above it.</summary>
    private static bool IsAncestor(Node ancestor, Node node)
    {
        if (ancestor.Children.Count == 0)
        {
            return ancestor == node; // most references are new: no walk to the top of a long thread for each
        }

        for (var n = node; n is not null; n = n.Parent)
        {
            if (n == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The nodes of these trees, each before the ones below it. The senders' References fields decide how deep a tree is, so nothing
    /// here calls itself for each level: some hundred messages could fill the stack, which ends every IMAP session (BUG-460).
    /// </summary>
    private static List<Node> TopDown(List<Node> roots)
    {
        var all = new List<Node>(roots);
        for (var i = 0; i < all.Count; i++)
        {
            all.AddRange(all[i].Children);
        }

        return all;
    }

    private static List<Node> Prune(List<Node> roots)
    {
        var all = TopDown(roots);
        for (var i = all.Count - 1; i >= 0; i--)
        {
            var n = all[i];
            n.Children = WithoutDummies(n.Children, atRoot: false);
            foreach (var c in n.Children)
            {
                c.Parent = n;
            }
        }

        return WithoutDummies(roots, atRoot: true);
    }

    /// <summary>Siblings whose own children are pruned already: empty dummies go, the children of others take their place.</summary>
    private static List<Node> WithoutDummies(List<Node> siblings, bool atRoot)
    {
        var result = new List<Node>(siblings.Count);
        foreach (var n in siblings)
        {
            if (n.Msg is null && (n.Children.Count < 2 || !atRoot))
            {
                foreach (var c in n.Children)
                {
                    c.Parent = null; // the caller sets it below the root
                }

                result.AddRange(n.Children);
                continue;
            }

            result.Add(n);
        }

        return result;
    }

    private static Message? First(Node n)
    {
        while (n.Msg is null && n.Children.Count > 0)
        {
            n = n.Children[0];
        }

        return n.Msg;
    }

    private static int ByDate(Node a, Node b)
    {
        var (x, y) = (First(a), First(b));
        if (x is null || y is null)
        {
            return (x is null).CompareTo(y is null);
        }

        var c = x.Date.UtcTicks.CompareTo(y.Date.UtcTicks);
        return c != 0 ? c : x.Seq.CompareTo(y.Seq);
    }

    private static void SortTree(List<Node> roots)
    {
        var all = TopDown(roots);
        for (var i = all.Count - 1; i >= 0; i--)
        {
            all[i].Children.Sort(ByDate);
        }

        roots.Sort(ByDate);
    }

    private static string Subject(Node n, out bool reply)
    {
        reply = false;
        var m = n.Msg ?? (n.Children.Count > 0 ? n.Children[0].Msg : null);
        if (m is null)
        {
            return "";
        }

        var s = ImapSort.CaseMap(ImapSort.BaseSubject(m.Subject, out var r));
        reply = n.Msg is not null && r;
        return s;
    }

    private static bool IsReply(Node n)
    {
        Subject(n, out var reply);
        return reply;
    }

    /// <summary>thread-members / thread-nested (RFC 5256 5): "1 2 (3)(4)" for a message, "(3)(4)" for a dummy.</summary>
    private static void Members(StringBuilder sb, Node root)
    {
        var next = new Stack<(Node? Node, char Mark)>();
        next.Push((root, ' '));
        while (next.TryPop(out var item))
        {
            if (item.Node is not { } n)
            {
                sb.Append(item.Mark);
                continue;
            }

            if (n.Msg is not null)
            {
                sb.Append(n.Msg.Number.ToString(CultureInfo.InvariantCulture));
                if (n.Children.Count > 0)
                {
                    sb.Append(' ');
                }
            }

            if (n.Children.Count == 1)
            {
                next.Push((n.Children[0], ' '));
                continue;
            }

            for (var i = n.Children.Count - 1; i >= 0; i--)
            {
                next.Push((null, ')'));
                next.Push((n.Children[i], ' '));
                next.Push((null, '('));
            }
        }
    }
}
