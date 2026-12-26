using Npgsql;

namespace BlueMail.MailStore.Search;

/// <summary>
/// Translates a <see cref="SearchNode"/> into a WHERE fragment over <c>mail.messages m</c>. Every value is a
/// parameter; no user text is ever spliced into SQL. Text folding (lower + unaccent) happens in PostgreSQL on both
/// sides, exactly as <see cref="PgTextFolder"/> does for the in-memory matcher.
/// </summary>
public sealed class SearchSql
{
    private readonly List<NpgsqlParameter> _params = [];
    private readonly IReadOnlyList<string> _myAddresses;
    private int _n;

    private SearchSql(IReadOnlyList<string> myAddresses) => _myAddresses = myAddresses.Select(a => a.ToLowerInvariant()).ToArray();

    public static (string Sql, IReadOnlyList<NpgsqlParameter> Parameters) Translate(SearchNode node, IReadOnlyList<string> myAddresses)
    {
        var t = new SearchSql(myAddresses);
        var sql = t.Node(node);
        return (sql, t._params);
    }

    private string P(object value)
    {
        var name = "s" + _n++;
        _params.Add(new NpgsqlParameter(name, value));
        return "@" + name;
    }

    private string Contains(string column, string value) =>
        $"public.f_unaccent(lower(coalesce({column}, ''))) LIKE '%' || {EscapeLike($"public.f_unaccent(lower({P(value)}))")} || '%'";

    // Escaped after f_unaccent, which turns the full-width ％ ＿ ＼ into the plain ones: escaped before, they became wildcards, and a
    // retention rule for "％" matched every message (BUG-427).
    private static string EscapeLike(string sql) => $@"replace(replace(replace({sql}, '\', '\\'), '%', '\%'), '_', '\_')";

    private static string SystemLabel(string key) => SystemLabels([key]);

    // One look-up for several system labels: "in any of" (category:primary's "no other tab") costs one probe, not one per label.
    private static string SystemLabels(IReadOnlyList<string> keys) =>
        $"EXISTS (SELECT 1 FROM mail.message_labels ml JOIN mail.labels l ON l.id = ml.label_id WHERE ml.tenant_id = m.tenant_id AND ml.message_id = m.id AND l.system_key IN ({string.Join(", ", keys.Select(k => $"'{k}'"))}))";

    private string Node(SearchNode node) => node switch
    {
        AndNode a => "(" + string.Join(" AND ", a.Items.Select(Node)) + ")",
        OrNode o when o.Items.Count > 1 && o.Items.All(i => i is InNode { Where: not InNode.Anywhere }) => SystemLabels(o.Items.Select(i => ((InNode)i).Where).ToList()),
        OrNode o => "(" + string.Join(" OR ", o.Items.Select(Node)) + ")",
        NotNode n => "NOT " + Node(n.Item),
        TextNode t => Text(t),
        AddressNode a => Address(a),
        FieldNode { Field: TextField.Subject } f => Contains("m.subject", f.Value),
        FieldNode { Field: TextField.List } f => Contains("m.list_id", f.Value),
        FieldNode { Field: TextField.FileName } f =>
            $"EXISTS (SELECT 1 FROM mail.attachments a WHERE a.tenant_id = m.tenant_id AND a.message_id = m.id AND NOT a.is_inline AND a.deleted_at IS NULL AND {Contains("a.file_name", f.Value)})",
        MessageIdNode id => $"m.rfc_message_id = {P(id.MessageId)}",
        LabelNode l => $"""
            EXISTS (SELECT 1 FROM mail.message_labels ml JOIN mail.labels l ON l.id = ml.label_id
                    WHERE ml.tenant_id = m.tenant_id AND ml.message_id = m.id AND l.deleted_at IS NULL
                      AND (public.f_unaccent(translate(lower(l.name), ' /', '--')) = public.f_unaccent({P(LabelKey(l.Name))}) OR lower(l.system_key) = {P(l.Name.ToLowerInvariant())}))
            """,
        InNode { Where: InNode.Anywhere } => "true",
        InNode i => SystemLabel(i.Where),
        IsNode { State: MessageState.Unread } => "NOT m.seen",
        IsNode { State: MessageState.Read } => "m.seen",
        IsNode { State: MessageState.Starred } => "m.flagged",
        IsNode { State: MessageState.Important } => "m.is_important",
        IsNode { State: MessageState.Snoozed } => SystemLabel("SNOOZED"),
        IsNode { State: MessageState.Muted } => "EXISTS (SELECT 1 FROM mail.threads th WHERE th.id = m.thread_id AND th.muted)",
        IsNode { State: MessageState.Pinned } => $"{P(Pinning.Keyword)} = ANY(m.keywords)",
        HasNode { What: HasWhat.Attachment } => "m.has_attachments",
        HasNode { What: HasWhat.UserLabels } => UserLabels(),
        HasNode { What: HasWhat.NoUserLabels } => "NOT " + UserLabels(),
        DateNode d => $"m.received_at {(d.After ? ">=" : "<")} {P(d.At.ToUniversalTime())}",
        SizeNode s => $"m.size {(s.Larger ? ">" : "<")} {P(s.Bytes)}",
        _ => throw new NotSupportedException(node.GetType().Name),
    };

    private static string UserLabels() =>
        "EXISTS (SELECT 1 FROM mail.message_labels ml JOIN mail.labels l ON l.id = ml.label_id WHERE ml.tenant_id = m.tenant_id AND ml.message_id = m.id AND l.system_key IS NULL AND l.deleted_at IS NULL)";

    /// <summary>Gmail's label form: lower case, spaces and "/" as "-" (compared accent-insensitively).</summary>
    public static string LabelKey(string name) => name.Trim().ToLowerInvariant().Replace(' ', '-').Replace('/', '-');

    private string Text(TextNode t)
    {
        var prepared = SearchText.Prepare(t.Text);
        if (string.IsNullOrWhiteSpace(prepared))
        {
            return "true"; // only punctuation: matches like Gmail (nothing to look for)
        }

        return "m.search_vector @@ " + Query(prepared, t.Phrase, P);
    }

    /// <summary>
    /// The tsquery of a prepared text. One character of a script without spaces is a prefix (the index has pairs of them), which the GIN
    /// index answers as well; inside a longer phrase it stays a word of its own.
    /// </summary>
    internal static string Query(string prepared, bool phrase, Func<string, string> parameter)
    {
        var words = prepared.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var singles = phrase && words.Length > 1 ? [] : words.Where(SearchText.IsSingle).Distinct().ToList();
        if (singles.Count == 0)
        {
            return $"{(phrase ? "phraseto_tsquery" : "plainto_tsquery")}('simple', public.f_unaccent({parameter(prepared)}))";
        }

        var parts = singles.Select(w => $"to_tsquery('simple', quote_literal(public.f_unaccent({parameter(w)})) || ':*')").ToList();
        if (words.Except(singles).ToList() is { Count: > 0 } others)
        {
            parts.Insert(0, $"plainto_tsquery('simple', public.f_unaccent({parameter(string.Join(' ', others))}))");
        }

        return "(" + string.Join(" && ", parts) + ")";
    }

    private string Address(AddressNode a)
    {
        if (a.Field == AddressField.DeliveredTo)
        {
            return a.Me ? $"m.delivered_to && {P(_myAddresses.ToArray())}" : $"{P(a.Value.ToLowerInvariant())} = ANY(m.delivered_to)";
        }

        if (a.Field == AddressField.From)
        {
            return a.Me
                ? $"lower(m.from_addr) = ANY({P(_myAddresses.ToArray())})"
                : Person("m.from_addr", "m.from_name", a);
        }

        var column = a.Field switch { AddressField.To => "m.to_addrs", AddressField.Cc => "m.cc_addrs", _ => "m.bcc_addrs" };
        var cond = a.Me
            ? $"lower(e->>'address') = ANY({P(_myAddresses.ToArray())})"
            : Person("e->>'address'", "e->>'name'", a);
        return $"EXISTS (SELECT 1 FROM jsonb_array_elements({column}) e WHERE {cond})";
    }

    private string Person(string address, string name, AddressNode a)
    {
        if (a.IsAddress)
        {
            return $"lower({address}) = lower({P(a.Value)})";
        }

        return a.IsDomain
            ? $"right(lower({address}), {P(a.Value.Length)}) = lower({P(a.Value)})"
            : $"({Contains(address, a.Value)} OR {Contains(name, a.Value)})";
    }
}
