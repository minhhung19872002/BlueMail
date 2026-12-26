import { Fragment, useEffect, useMemo, useRef, useState } from "react";
import { App, Button, Checkbox, Dropdown, Empty, Space, Spin, Tag, Tooltip, Typography, type MenuProps } from "antd";
import { ArrowDownOutlined, ClockCircleOutlined, DeleteOutlined, ExclamationCircleOutlined, ExclamationOutlined, FlagFilled, FlagOutlined, FolderAddOutlined, FolderOpenOutlined, InboxOutlined, LeftOutlined, MailOutlined, PaperClipOutlined, PushpinFilled, PushpinOutlined, ReadOutlined, ReloadOutlined, RightOutlined, SortAscendingOutlined, SortDescendingOutlined, StarFilled, StarOutlined, StopOutlined, TagOutlined, UndoOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import type { ConversationSummary, LabelSummary } from "../../api/types";
import { ApiError } from "../../api/client";
import { dateTime, listTime } from "../../format";
import { useMe, useUserFormat } from "../../session";
import { act, getBulkJob, getSnoozed, listConversations, mailKeys, maxBulk, maxSelection, rowId, rowsOf, scopeKey, startBulkJob, type ListScope, type MailAction, type Rows } from "./mailApi";
import { SnoozeMenu } from "./SnoozeMenu";
import { useShortcuts } from "./ShortcutHost";
import { inverse } from "./shortcuts";
import { baseSubject, createRulePath, ruleCriteria } from "./rules";
import { useSettings, type HoverAction } from "../settings/settingsApi";
import { useMailTargets } from "../../store/mailTarget";
import { useNavigate } from "react-router-dom";
import dayjs from "dayjs";
import { snoozePresets } from "./snooze";
import { composeApi } from "../compose/composeApi";
import { useCompose } from "../compose/composeStore";
import { avatarColor, bothQueries, dateGroup, initials, senderParts, type DateGroup } from "./mailView";
import type { ListSort } from "../../api/types";
import { useAsk } from "../../useAsk";
import { holds, useMyAddresses } from "./useMyAddresses";
import { useOwnMailbox } from "../../store/mailbox";

export const dragType = "application/x-bluemail-threads";

interface Props {
  scope: ListScope;
  systemKey: string | null;
  labels: LabelSummary[];
  title: string;
  openThreadId: string | null;
  /** The open one is this message (conversation view off). */
  openMessageId?: string | null;
  /** messageId: the row is that one message, not the conversation. */
  onOpen: (threadId: string, latestMessageId: string, messageId?: string | null) => void;
  /** Narrow list beside the reading pane: each conversation as a three-line card (Outlook). */
  cards?: boolean;
  /** Changes the list order (Outlook "Sort by"); the menu is hidden without it. */
  onSort?: (sort: ListSort, asc: boolean) => void;
  /** Outlook keeps Jump to and Filter beside Sort, in the one bar over the list. */
  filters?: React.ReactNode;
  /** The list is a search the user typed (no pinned group then, as Outlook). */
  search?: boolean;
  /** Outlook "Save search": keeps the search as a search folder. */
  saveSearch?: () => void;
}

/** Conversation list (PROMPT 6.2): cursor pages, selection, bulk and hover actions, drag to a label. */
export function ConversationList({ scope, systemKey, labels, title, openThreadId, openMessageId = null, onOpen, cards = false, onSort, filters, search = false, saveSearch }: Props) {
  const { t } = useTranslation();
  const { message, modal } = App.useApp();
  const me = useMe();
  const { mine } = useMyAddresses();
  const own = useOwnMailbox();
  const fmt = useUserFormat();
  const qc = useQueryClient();
  const [cursors, setCursors] = useState<(string | null)[]>([null]);
  const [selected, setSelectedRaw] = useState<Set<string>>(new Set());
  // "All N conversations of this list" beyond one request's limit: the action becomes a background job (PROMPT 8.3).
  const [allMatching, setAllMatching] = useState(false);
  const setSelected = (v: Set<string> | ((s: Set<string>) => Set<string>)) => {
    setAllMatching(false);
    setSelectedRaw(v);
  };
  const cursor = cursors[cursors.length - 1] ?? null;
  const key = scopeKey(scope);

  const settings = useSettings();
  const pageSize = settings?.pageSize ?? 50;
  const threads = settings?.conversationView ?? true;
  const page = useQuery({
    queryKey: [...mailKeys.list(key, cursor), pageSize, threads],
    queryFn: () => listConversations(scope, cursor, pageSize, threads),
    placeholderData: (prev) => prev,
  });
  // Outlook "Pin": pinned conversations of this folder (and tab/filter) sit above the dated list, on the first page
  // (not in searches or Snoozed).
  const showPinned = !search && scope.labelId !== null && systemKey !== "SNOOZED";
  const pinnedQ = useQuery({
    queryKey: [...mailKeys.list(`${key}|pinned`, null), threads],
    queryFn: () => listConversations({ labelId: scope.labelId, q: bothQueries(scope.q, "is:pinned") }, null, 50, threads),
    enabled: showPinned,
  });
  const pinned = showPinned ? pinnedQ.data?.items ?? [] : [];
  const items = (page.data?.items ?? []).filter((c) => !showPinned || !c.pinned);
  // Conversation view off: a row is one message, and so is what is checked, opened, dragged and changed (BUG-618). The rows say so
  // themselves: the copy kept for offline use always has conversations.
  const single = !!(page.data?.items[0] ?? pinned[0])?.messageId;
  const lines = cursors.length === 1 ? [...pinned, ...items] : items; // the rows on screen, pinned ones first
  const now = useMemo(() => new Date(), [page.data]);
  const labelById = useMemo(() => new Map(labels.map((l) => [l.id, l])), [labels]);
  const userLabels = labels.filter((l) => l.systemKey === null);
  const start = (cursors.length - 1) * pageSize;

  const snoozed = useQuery({ queryKey: ["snoozed"], queryFn: getSnoozed, enabled: systemKey === "SNOOZED" });
  const snoozedUntil = useMemo(() => new Map((snoozed.data ?? []).map((s) => [s.threadId, s.untilAt])), [snoozed.data]);

  const runBulk = async (action: MailAction, labelId?: string, snoozeUntil?: Date, query = scope.q) => {
    const key = "bm-bulk";
    try {
      let job = await startBulkJob({ action, labelId, fromLabelId: action === "moveTo" ? scope.labelId ?? undefined : undefined,
        snoozeUntil: snoozeUntil?.toISOString(), scopeLabelId: scope.labelId, query, messagesOnly: single });
      setSelected(new Set());
      while (job.status === "QUEUED" || job.status === "RUNNING") {
        void message.open({ key, type: "loading", content: job.total === 0 ? t("mail.bulk.preparing") : t("mail.bulk.running", { done: job.done, total: job.total }), duration: 0 });
        await new Promise((r) => window.setTimeout(r, 1500));
        job = await getBulkJob(job.id);
      }
      if (job.status === "DONE") void message.open({ key, type: "success", content: t("mail.bulk.done", { count: job.done }) });
      else void message.open({ key, type: "error", content: t("mail.bulk.failed", { done: job.done, total: job.total }) });
    } catch (e) {
      void message.open({ key, type: "error", content: e instanceof ApiError && e.title ? e.title : t("errors.actionFailed") });
    }
    await qc.invalidateQueries({ queryKey: mailKeys.lists });
    await qc.invalidateQueries({ queryKey: mailKeys.labels });
    if (action === "snooze" || action === "unsnooze") await qc.invalidateQueries({ queryKey: ["snoozed"] });
  };

  const ask = useAsk();
  // What "undo" takes back: the last action done here, by a key or a button. Null after a background job, which it cannot take back.
  const lastAction = useRef<{ action: MailAction; threadIds: string[] } | null>(null);
  const run = async (action: MailAction, threadIds: string[], labelId?: string, snoozeUntil?: Date, undoing = false) => {
    if (action === "deleteForever" && threadIds.length > 0 && !(await ask(t("mail.deleteForeverTitle"), t("mail.deleteForeverBody"), t("mail.deleteForever")))) return;
    // "All of this list" is what the selection means, never one row's own buttons, its menu or "undo": deleting one conversation
    // deleted all of them (BUG-614).
    if (allMatching && threadIds.length === selected.size && threadIds.every((id) => selected.has(id))) {
      lastAction.current = null;
      return runBulk(action, labelId, snoozeUntil);
    }
    if (threadIds.length === 0) return;
    if (threadIds.length > maxSelection) {
      message.warning(t("mail.selectionTooLarge", { max: maxSelection }));
      return;
    }
    const before = lastAction.current;
    const now = undoing ? null : { action, threadIds };
    lastAction.current = now;
    try {
      await act({ action, ...rowsOf(threadIds, single), labelId, fromLabelId: action === "moveTo" ? scope.labelId ?? undefined : undefined, snoozeUntil: snoozeUntil?.toISOString() }).catch((e: unknown) => {
        if (lastAction.current === now) lastAction.current = before; // not done: nothing to take back
        throw e;
      });
      if (action === "snooze" || action === "unsnooze") await qc.invalidateQueries({ queryKey: ["snoozed"] });
      setSelected(new Set());
      await qc.invalidateQueries({ queryKey: mailKeys.lists });
      await qc.invalidateQueries({ queryKey: mailKeys.labels });
      if (single) await qc.invalidateQueries({ queryKey: ["thread"] });
      else for (const id of threadIds) await qc.invalidateQueries({ queryKey: mailKeys.thread(id) });
      const done: Partial<Record<MailAction, string>> = {
        archive: "mail.done.archived", trash: "mail.done.trashed", spam: "mail.done.spam", deleteForever: "mail.done.deleted",
        moveTo: "mail.done.moved", untrash: "mail.done.restored", notSpam: "mail.done.restored", snooze: "mail.done.snoozed", unsnooze: "mail.done.unsnoozed",
      };
      const k = done[action];
      if (k) message.success(t(k, { count: threadIds.length }));
    } catch (e) {
      message.error(e instanceof ApiError && e.title ? e.title : t("errors.actionFailed"));
    }
  };

  const sel = [...selected];
  const navigate = useNavigate();
  const openCompose = useCompose((s) => s.open);

  /**
   * Outlook's right-click menu on a conversation: it acts on the checked conversations when the clicked one is
   * among them, else on the clicked one alone.
   */
  const contextMenu = (c: ConversationSummary): MenuProps => {
    const ids = selected.has(rowId(c)) ? sel : [rowId(c)];
    const one = ids.length === 1;
    const unread = c.unreadCount > 0;
    const inbox = labels.find((l) => l.systemKey === "INBOX");
    const labelItems = (prefix: string) => (userLabels.length === 0
      ? [{ key: `${prefix}:none`, label: t("mail.noUserLabels"), disabled: true }]
      : userLabels.map((l) => ({ key: `${prefix}:${l.id}`, label: l.name })));
    const sender = c.participants.find((p) => !holds(mine, p.address))?.address;
    return {
      items: [
        { key: "reply", label: t("ribbon.reply"), disabled: !one },
        { key: "replyAll", label: t("ribbon.replyAll"), disabled: !one },
        { key: "forward", label: t("ribbon.forward"), disabled: !one },
        { type: "divider" },
        systemKey === "TRASH" ? { key: "deleteForever", label: t("mail.deleteForever"), danger: true } : { key: "trash", label: t("mail.delete") },
        ...(systemKey === "INBOX" ? [{ key: "archive", label: t("mail.archive") }] : []),
        { key: "move", label: t("ribbon.move"), children: [
          ...(inbox && systemKey !== "INBOX" ? [{ key: `move:${inbox.id}`, label: t("labels.inbox") }] : []),
          ...labelItems("move"),
        ] },
        { key: "copy", label: t("mail.copyTo"), children: labelItems("copy") },
        { type: "divider" },
        { key: unread ? "markRead" : "markUnread", label: unread ? t("mail.markRead") : t("mail.markUnread") },
        { key: c.pinned ? "unpin" : "pin", label: c.pinned ? t("mail.unpin") : t("mail.pin") },
        { key: "categorize", label: t("ribbon.categorize"), children: labelItems("copy") },
        { key: c.starred ? "unstar" : "star", label: c.starred ? t("ribbon.unflag") : t("ribbon.flag") },
        ...(systemKey !== "SNOOZED" && systemKey !== "TRASH" && systemKey !== "SPAM"
          ? [{ key: "snooze", label: t("ribbon.snooze"), children: snoozePresets(dayjs(), me.timeZone || "UTC").map((p) => ({ key: `snooze:${p.at.toISOString()}`, label: t(`snooze.${p.key}`) })) }]
          : []),
        { key: "quickActions", label: t("mail.setQuickActions") },
        { type: "divider" },
        systemKey === "SPAM" ? { key: "notSpam", label: t("mail.notSpam") } : { key: "spam", label: t("ribbon.report") },
        { type: "divider" },
        { key: "related", label: t("mail.findRelated"), children: [
          ...(sender ? [{ key: "fromSender", label: t("mail.fromSender") }] : []),
          { key: "inConversation", label: t("mail.inConversation") },
        ] },
        { key: "view", label: t("mail.view"), children: [{ key: "newWindow", label: t("mail.openNewWindow") }] },
        // Outlook "Rules": a filter made from this conversation, finished in the filter editor.
        ...(own ? [{ key: "rules", label: t("mail.rules.menu"), children: [
          ...(sender ? [{ key: "rule:from", label: t("mail.rules.fromSender", { address: sender }) }] : []),
          ...(baseSubject(c.subject) ? [{ key: "rule:subject", label: t("mail.rules.withSubject") }] : []),
          { key: "rule:manage", label: t("mail.rules.manage") },
        ] }] : []),
      ],
      onClick: ({ key }) => {
        const [k, arg] = key.split(/:(.*)/s) as [string, string | undefined];
        if (k === "reply" || k === "replyAll" || k === "forward") {
          void composeApi.fromMessage(c.latestMessageId, k).then((initial) => openCompose({ initial }), () => void message.error(t("errors.actionFailed")));
        } else if (k === "move" && arg && arg !== "none") void run("moveTo", ids, arg);
        else if (k === "copy" && arg && arg !== "none") void run("addLabel", ids, arg);
        else if (k === "snooze" && arg) void run("snooze", ids, undefined, new Date(arg));
        else if (k === "quickActions") navigate("/settings#hover-actions");
        else if (k === "rule" && arg === "from" && sender) navigate(createRulePath(ruleCriteria("from", sender)));
        else if (k === "rule" && arg === "subject") navigate(createRulePath(ruleCriteria("subject", baseSubject(c.subject))));
        else if (k === "rule" && arg === "manage") navigate("/settings/filters");
        else if (k === "fromSender" && sender) navigate(`/mail/search?q=${encodeURIComponent(`from:${sender}`)}`);
        else if (k === "inConversation") onOpen(c.threadId, c.latestMessageId);
        else if (k === "newWindow") {
          const url = new URL(window.location.href);
          url.searchParams.set("t", c.threadId);
          if (c.messageId) url.searchParams.set("m", c.messageId);
          else url.searchParams.delete("m");
          window.open(url.toString(), "_blank", "popup,width=1000,height=800");
        } else if (["trash", "deleteForever", "archive", "markRead", "markUnread", "pin", "unpin", "star", "unstar", "spam", "notSpam"].includes(k)) {
          void run(k as MailAction, ids);
        }
      },
    };
  };
  const markAllRead = () => void runBulk("markRead", undefined, undefined, bothQueries(scope.q, "is:unread"));
  // The ribbon acts on the checked conversations (Outlook); "select all N" stays with the list's own bar.
  const setTarget = useMailTargets((s) => s.setList);
  useEffect(() => {
    if (selected.size === 0) { setTarget(null); return; }
    const picked = [...pinned, ...items].filter((c) => selected.has(rowId(c)));
    setTarget({
      rows: rowsOf([...selected], single), count: selected.size, messageIds: picked.map((c) => c.latestMessageId), unread: picked.some((c) => c.unreadCount > 0), starred: picked.length > 0 && picked.every((c) => c.starred),
      pinned: picked.length > 0 && picked.every((c) => c.pinned), leave: () => setSelected(new Set()),
    });
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [selected, page.data, pinnedQ.data]);
  useEffect(() => () => setTarget(null), [setTarget]);
  // Keyboard (PROMPT 6.12): a focused row moves with j/k; actions go to the selection, or to the focused row.
  // The row is remembered by its conversation: new mail moves the rows, and a key pressed then acted on another one (BUG-616).
  const [focus, setFocus] = useState<{ id: string | null; at: number }>({ id: null, at: 0 });
  const found = lines.findIndex((c) => rowId(c) === focus.id);
  const focused = found >= 0 ? found : Math.max(0, Math.min(focus.at, lines.length - 1)); // gone: the one that took its place
  const focusedId = lines[focused] ? rowId(lines[focused]!) : null;
  useEffect(() => { if (focusedId) setFocus({ id: focusedId, at: focused }); }, [focusedId, focused]);
  const setFocused = (to: (f: number) => number) => { const at = to(focused); setFocus({ id: lines[at] ? rowId(lines[at]!) : null, at }); };
  // The last page was emptied: the one before it, not "nothing here" (BUG-617).
  const emptied = cursors.length > 1 && !page.isPlaceholderData && page.data?.items.length === 0;
  useEffect(() => { if (emptied) setCursors((c) => (c.length > 1 ? c.slice(0, -1) : c)); }, [emptied, cursors.length]);
  const target = () => (sel.length > 0 ? sel : focusedId ? [focusedId] : []);
  const act1 = (action: MailAction) => void run(action, target());
  useShortcuts({
    next: () => setFocused((f) => Math.max(0, Math.min(f + 1, lines.length - 1))),
    prev: () => setFocused((f) => Math.max(f - 1, 0)),
    open: () => { const c = lines[focused]; if (c) onOpen(c.threadId, c.latestMessageId, c.messageId); },
    select: () => { if (focusedId) setSelected((s) => { const n = new Set(s); if (n.has(focusedId)) n.delete(focusedId); else n.add(focusedId); return n; }); },
    selectAll: () => setSelected(new Set(lines.map(rowId))),
    markAllRead,
    undo: () => {
      const last = lastAction.current;
      const back = last && inverse[last.action];
      if (last && back) void run(back as MailAction, last.threadIds, undefined, undefined, true);
    },
  }, openThreadId === null);
  // As in the ribbon, the ticked conversations win over the one open beside the list: "#" deleted that one, not those.
  useShortcuts({
    selectNone: () => setSelected(new Set()),
    archive: () => act1("archive"),
    trash: () => act1("trash"),
    spam: () => act1("spam"),
    star: () => act1(lines[focused]?.starred && sel.length === 0 ? "unstar" : "star"),
    important: () => act1("important"),
    notImportant: () => act1("notImportant"),
    markRead: () => act1("markRead"),
    markUnread: () => act1("markUnread"),
    mute: () => act1("mute"),
    label: () => document.querySelector<HTMLElement>("[data-shortcut=label]")?.click(),
    move: () => document.querySelector<HTMLElement>("[data-shortcut=move]")?.click(),
    snooze: () => document.querySelector<HTMLElement>("[data-shortcut=snooze]")?.click(),
  }, openThreadId === null || selected.size > 0);
  const allOnPage = lines.length > 0 && lines.every((c) => selected.has(rowId(c)));
  const inTrash = systemKey === "TRASH";
  const inSpam = systemKey === "SPAM";

  const labelMenu = (action: MailAction): MenuProps => ({
    items: userLabels.length === 0
      ? [{ key: "none", label: t("mail.noUserLabels"), disabled: true }]
      : userLabels.map((l) => ({ key: l.id, label: l.name })),
    onClick: ({ key: id }) => void run(action, sel, id),
  });

  const sortLabel = t("mail.sort.label", { order: t(`mail.sort.${scope.sort ?? "date"}.${scope.asc ? "asc" : "desc"}`) });
  const toolbar = (
    <div className="bm-list-toolbar" role="toolbar" aria-label={t("mail.toolbar")}>
      <Checkbox
        checked={allOnPage}
        indeterminate={selected.size > 0 && !allOnPage}
        onChange={(e) => setSelected(e.target.checked ? new Set(lines.map(rowId)) : new Set())}
        aria-label={t("mail.selectPage")}
      />
      <Tooltip title={t("mail.refresh")}>
        <Button type="text" icon={<ReloadOutlined />} aria-label={t("mail.refresh")} onClick={() => void page.refetch()} />
      </Tooltip>
      {filters}
      {onSort && (
        <Dropdown trigger={["click"]} menu={{
          selectable: true,
          selectedKeys: [`${scope.sort ?? "date"}:${scope.asc ? "asc" : "desc"}`],
          items: ([["date", false], ["from", true], ["from", false], ["subject", true], ["subject", false], ["size", false], ["size", true]] as [ListSort, boolean][])
            .map(([s, a]) => ({ key: `${s}:${a ? "asc" : "desc"}`, label: t(`mail.sort.${s}.${a ? "asc" : "desc"}`) })),
          onClick: ({ key }) => { const [s, a] = key.split(":"); onSort(s as ListSort, a === "asc"); },
        }}>
          {/* The order is in the name and the tip, and ticked in the menu; Outlook shows only the icon too. */}
          <Button type="text" icon={scope.asc ? <SortAscendingOutlined /> : <SortDescendingOutlined />} aria-label={sortLabel} title={sortLabel} />
        </Dropdown>
      )}
      {saveSearch && selected.size === 0 && (
        <Tooltip title={t("mail.searchFolders.save")}>
          <Button type="text" size="small" icon={<FolderAddOutlined />} onClick={saveSearch}>{t("mail.searchFolders.saveShort")}</Button>
        </Tooltip>
      )}
      {selected.size === 0 && (items.some((c) => c.unreadCount > 0) || (scope.labelId !== null && (labelById.get(scope.labelId)?.unread ?? 0) > 0)) && (
        // Outlook "Mark all as read": every unread conversation of this list, not only this page (a background job).
        <Tooltip title={t("mail.markAllRead")}>
          <Button type="text" className="bm-ribbon-dup" icon={<ReadOutlined />} aria-label={t("mail.markAllRead")}
            onClick={markAllRead} />
        </Tooltip>
      )}
      {selected.size === 0 && (systemKey === "TRASH" || systemKey === "SPAM") && items.length > 0 && !search && (
        // Outlook "Empty Folder" (Deleted Items / Junk): everything in it, deleted forever after a confirmation.
        <Button type="text" danger icon={<DeleteOutlined />} onClick={() => modal.confirm({
          title: t(systemKey === "TRASH" ? "mail.emptyFolder.trashTitle" : "mail.emptyFolder.spamTitle"),
          content: t("mail.emptyFolder.body"), okText: t("mail.emptyFolder.ok"), okButtonProps: { danger: true },
          onOk: () => void runBulk("deleteForever", undefined, undefined, scope.q),
        })}>{t("mail.emptyFolder.button")}</Button>
      )}
      {selected.size > 0 && (
        <Space size={0} wrap className={allMatching ? undefined : "bm-ribbon-dup"}>
          {!inTrash && !inSpam && systemKey === "INBOX" && (
            <Tooltip title={t("mail.archive")}><Button type="text" icon={<InboxOutlined />} aria-label={t("mail.archive")} onClick={() => void run("archive", sel)} /></Tooltip>
          )}
          {!inSpam && !inTrash && (
            <Tooltip title={t("mail.reportSpam")}><Button type="text" icon={<ExclamationCircleOutlined />} aria-label={t("mail.reportSpam")} onClick={() => void run("spam", sel)} /></Tooltip>
          )}
          {inSpam && <Button type="text" icon={<UndoOutlined />} onClick={() => void run("notSpam", sel)}>{t("mail.notSpam")}</Button>}
          {inTrash ? (
            <>
              <Button type="text" icon={<UndoOutlined />} onClick={() => void run("untrash", sel)}>{t("mail.restore")}</Button>
              <Button type="text" danger icon={<StopOutlined />} onClick={() => void run("deleteForever", sel)}>{t("mail.deleteForever")}</Button>
            </>
          ) : (
            <Tooltip title={t("mail.delete")}><Button type="text" icon={<DeleteOutlined />} aria-label={t("mail.delete")} onClick={() => void run("trash", sel)} /></Tooltip>
          )}
          {inSpam && <Button type="text" danger icon={<StopOutlined />} onClick={() => void run("deleteForever", sel)}>{t("mail.deleteForever")}</Button>}
          {!inTrash && !inSpam && systemKey !== "SNOOZED" && <SnoozeMenu onSnooze={(until) => void run("snooze", sel, undefined, until)} />}
          {systemKey === "SNOOZED" && <Button type="text" onClick={() => void run("unsnooze", sel)}>{t("snooze.unsnooze")}</Button>}
          <Tooltip title={t("mail.markRead")}><Button type="text" icon={<MailOutlined />} aria-label={t("mail.markRead")} onClick={() => void run("markRead", sel)} /></Tooltip>
          <Button type="text" onClick={() => void run("markUnread", sel)}>{t("mail.markUnread")}</Button>
          <Dropdown menu={labelMenu("moveTo")} trigger={["click"]}>
            <Button type="text" icon={<FolderOpenOutlined />} aria-label={t("mail.moveTo")} data-shortcut="move">{t("mail.moveTo")}</Button>
          </Dropdown>
          <Dropdown menu={labelMenu("addLabel")} trigger={["click"]}>
            <Button type="text" icon={<TagOutlined />} aria-label={t("mail.labelAs")} data-shortcut="label">{t("mail.labelAs")}</Button>
          </Dropdown>
        </Space>
      )}
      <span className="bm-header-spacer" />
      {page.data && (scope.sort ?? "date") !== page.data.sort && <Typography.Text type="secondary" className="bm-sort-note">{t("mail.sort.tooBig")}</Typography.Text>}
      <span className="bm-pager">
      {page.data && page.data.total > 0 && (
        <Typography.Text type="secondary" className="bm-range">
          {page.data.totalExact
            ? t("mail.range", { from: start + 1, to: start + page.data.items.length, total: page.data.total })
            : t("mail.rangeMany", { from: start + 1, to: start + page.data.items.length })}
        </Typography.Text>
      )}
      <Button type="text" icon={<LeftOutlined className="bm-flip-rtl" />} aria-label={t("mail.newer")} disabled={cursors.length <= 1}
        onClick={() => { setCursors((c) => c.slice(0, -1)); setSelected(new Set()); }} />
      <Button type="text" icon={<RightOutlined className="bm-flip-rtl" />} aria-label={t("mail.older")} disabled={!page.data?.nextCursor}
        onClick={() => { setCursors((c) => [...c, page.data!.nextCursor]); setSelected(new Set()); }} />
      </span>
    </div>
  );

  if (page.isPending) return <>{toolbar}<Spin className="bm-list-spin" /></>;
  // A broken search query is explained (the server says what is wrong), never shown as "no results".
  if (page.isError) {
    const e = page.error;
    return <>{toolbar}<Empty description={e instanceof ApiError && e.code.startsWith("search_") ? e.title : t("errors.loadList")} /></>;
  }

  const rowFor = (c: ConversationSummary, i: number) => (
    <Row
      key={rowId(c)}
      c={c}
      focused={i === focused && (settings?.keyboardShortcuts ?? false)}
      // Clicked, or reached with Tab: the shortcuts are about this row, not still about the first one.
      onFocus={() => setFocused(() => i)}
      open={c.threadId === openThreadId && (!c.messageId || !openMessageId || c.messageId === openMessageId)}
      checked={selected.has(rowId(c))}
      onCheck={(v) => setSelected((s) => { const n = new Set(s); if (v) n.add(rowId(c)); else n.delete(rowId(c)); return n; })}
      onOpen={() => onOpen(c.threadId, c.latestMessageId, c.messageId)}
      onAction={(a) => void run(a, [rowId(c)])}
      labels={c.labelIds.map((id) => labelById.get(id)).filter((l): l is LabelSummary => !!l && l.systemKey === null && l.showInMessageList)}
      dragRows={() => ({ ...rowsOf(selected.has(rowId(c)) ? sel : [rowId(c)], single), ...((inTrash || inSpam) && scope.labelId ? { fromLabelId: scope.labelId } : {}) })}
      myAddresses={mine}
      time={snoozedUntil.has(c.threadId) ? t("snooze.until", { time: dateTime(snoozedUntil.get(c.threadId)!, fmt) }) : listTime(c.lastMessageAt, fmt)}
      systemKey={systemKey}
      cards={cards}
      previewText={settings?.previewText ?? true}
      previewAttachments={settings?.previewAttachments ?? true}
      hoverActions={settings?.hoverActions ?? ["archive", "trash", "pin", "read"]}
      contextMenu={() => contextMenu(c)}
      onSnooze={(until) => void run("snooze", [rowId(c)], undefined, until)}
    />
  );

  return (
    <>
      {toolbar}
      {(allOnPage || allMatching) && page.data && page.data.total > lines.length && (
        <div className="bm-select-all" role="status">
          {!allMatching && <>{t("mail.allOnPageSelected", { count: lines.length })}{" "}</>}
          {allMatching
            ? <Typography.Text strong>{t("mail.bulk.allSelected", { count: Math.min(page.data.total, maxBulk) })}</Typography.Text>
            : page.data.total <= maxSelection
              ? <Button type="link" onClick={() => void selectAllMatching(scope, page.data!.total, !single, setSelected)}>{t("mail.selectAllMatching", { count: page.data.total })}</Button>
              : <Button type="link" onClick={() => setAllMatching(true)}>
                  {page.data.total > maxBulk ? t("mail.bulk.selectFirst", { max: maxBulk }) : t("mail.selectAllMatching", { count: page.data.total })}
                </Button>}
        </div>
      )}
      {items.length === 0 && pinned.length === 0 ? (
        <Empty className="bm-empty" description={t("mail.emptyLabel", { label: title })} />
      ) : (
        <ul className={(cards ? "bm-conv-list bm-cards" : "bm-conv-list") + (settings?.showSenderImages === false ? " bm-no-avatars" : "")} aria-label={title}>
          {cursors.length === 1 && pinned.length > 0 && (
            <>
              <li className="bm-group-hdr" role="presentation"><span role="heading" aria-level={3}><PushpinOutlined /> {t("mail.group.pinned")}</span></li>
              {pinned.map(rowFor)}
            </>
          )}
          {items.map((c, i) => {
            // Date headings, as Outlook groups the list "By date" (snoozed mail is ordered by wake-up time: no headings).
            // Date headings only make sense when the list is by date.
            const byDate = (page.data?.sort ?? "date") === "date";
            const group: DateGroup | null = systemKey === "SNOOZED" || !byDate ? null : dateGroup(new Date(c.lastMessageAt), now, fmt.timeZone, me.weekStart ?? 1);
            const prev = i > 0 && systemKey !== "SNOOZED" ? dateGroup(new Date(items[i - 1]!.lastMessageAt), now, fmt.timeZone, me.weekStart ?? 1) : null;
            return (
            <Fragment key={rowId(c)}>
            {group && group !== prev && <li className="bm-group-hdr" role="presentation"><span role="heading" aria-level={3}>{t(`mail.group.${group}`)}</span></li>}
            {rowFor(c, i + lines.length - items.length)}
            </Fragment>
            );
          })}
        </ul>
      )}
    </>
  );
}

async function selectAllMatching(scope: ListScope, total: number, threads: boolean, set: (s: Set<string>) => void) {
  const ids: string[] = [];
  let cursor: string | null = null;
  do {
    const p = await listConversations(scope, cursor, 100, threads);
    ids.push(...p.items.map(rowId));
    cursor = p.nextCursor;
  } while (cursor && ids.length < total && ids.length < maxSelection);
  set(new Set(ids));
}

/** Attachment names under a conversation (Outlook shows the first files and "+N"). */
function AttachmentChips({ names }: { names: string[] }) {
  if (names.length === 0) return null;
  return (
    <span className="bm-att-chips">
      {names.slice(0, 3).map((n) => <Tag key={n} icon={<PaperClipOutlined />}>{n}</Tag>)}
      {names.length > 3 && <span className="bm-att-more">+{names.length - 3}</span>}
    </span>
  );
}

/** A long menu opened near the bottom flips up past the top edge: move it back inside the window (Outlook keeps it on screen). */
function keepOnScreen() {
  const fit = () => {
    const el = document.querySelector<HTMLElement>(".bm-ctx-menu:not(.ant-dropdown-hidden)");
    if (!el) return;
    const r = el.getBoundingClientRect();
    if (r.top >= 8 && r.bottom <= window.innerHeight - 8) return;
    // The popup is placed with top or bottom; pin it from the top instead, inside the window.
    el.style.bottom = "auto";
    el.style.top = `${Math.max(8, Math.min(r.top, window.innerHeight - 8 - r.height)) + window.scrollY}px`;
  };
  window.setTimeout(fit, 30);
  window.setTimeout(fit, 250); // after the opening animation
}

interface RowProps {
  c: ConversationSummary;
  open: boolean;
  checked: boolean;
  onCheck: (v: boolean) => void;
  onOpen: () => void;
  onAction: (a: MailAction) => void;
  labels: LabelSummary[];
  dragRows: () => Rows;
  myAddresses: string[];
  time: string;
  systemKey: string | null;
  focused: boolean;
  onFocus: () => void;
  cards: boolean;
  /** Outlook View > Message preview: the first words of the text, and the attachment names, under the subject. */
  previewText: boolean;
  previewAttachments: boolean;
  hoverActions: HoverAction[];
  onSnooze: (until: Date) => void;
  /** Built when the menu opens (Outlook's right-click menu). */
  contextMenu: () => MenuProps;
}

function Row({ c, open, checked, onCheck, onOpen, onAction, labels, dragRows, myAddresses, time, systemKey, focused, onFocus, cards, previewText, previewAttachments, hoverActions, onSnooze, contextMenu }: RowProps) {
  const { t } = useTranslation();
  const ref = useRef<HTMLLIElement>(null);
  // The keyboard cursor (j/k) is visible and keeps the row on screen.
  useEffect(() => { if (focused) ref.current?.scrollIntoView({ block: "nearest" }); }, [focused]);
  const unread = c.unreadCount > 0;
  const senders = senderParts(c.participants, myAddresses);
  const [menu, setMenu] = useState<MenuProps | null>(null);
  return (
    <Dropdown trigger={["contextMenu"]} rootClassName="bm-ctx-menu" menu={menu ?? { items: [] }} onOpenChange={(o) => { setMenu(o ? contextMenu() : null); if (o) keepOnScreen(); }}>
    <li
      ref={ref}
      onFocus={onFocus}
      className={`bm-conv${unread ? " bm-unread" : ""}${open ? " bm-open" : ""}${checked ? " bm-checked" : ""}${focused ? " bm-kbd-focus" : ""}`}
      draggable
      onDragStart={(e) => {
        e.dataTransfer.setData(dragType, JSON.stringify(dragRows()));
        e.dataTransfer.effectAllowed = "move";
      }}
    >
      <Checkbox checked={checked} onChange={(e) => onCheck(e.target.checked)} aria-label={t("mail.selectConversation")} />
      <button type="button" className="bm-icon-btn" aria-pressed={c.starred} aria-label={c.starred ? t("mail.unstar") : t("mail.star")}
        onClick={() => onAction(c.starred ? "unstar" : "star")}>
        {c.starred ? <StarFilled className="bm-star-on" /> : <StarOutlined />}
      </button>
      <button type="button" className="bm-icon-btn" aria-pressed={c.important} aria-label={c.important ? t("mail.notImportant") : t("mail.important")}
        onClick={() => onAction(c.important ? "notImportant" : "important")}>
        <span className={c.important ? "bm-important-on" : "bm-important-off"} aria-hidden>❯</span>
      </button>
      {cards && (() => {
        const who = c.participants.find((p) => !holds(myAddresses, p.address)) ?? c.participants[0];
        return who ? <span className="bm-avatar" aria-hidden style={{ background: avatarColor(who.address) }}>{initials(who.name, who.address)}</span> : <span />;
      })()}
      {cards ? (
      <button type="button" className="bm-conv-main bm-card" onClick={onOpen} aria-current={open ? "true" : undefined}>
        <span className="bm-card-top">
          <span className="bm-conv-from">
            {senders.map((s, i) => (
              <span key={i} className={s.unread ? "bm-strong" : undefined}>{i > 0 ? ", " : ""}{s.me ? t("mail.me") : s.text}</span>
            ))}
            {c.messageCount > 1 && <span className="bm-conv-count">{c.messageCount}</span>}
          </span>
          <span className="bm-conv-time">{c.pinned && <PushpinFilled className="bm-pin-mark" aria-label={t("mail.pinned")} />}<PriorityMark priority={c.priority} />{c.hasAttachments && <PaperClipOutlined aria-label={t("mail.hasAttachments")} />} {time}</span>
        </span>
        <span className={unread ? "bm-card-subject bm-strong bm-unread-accent" : "bm-card-subject"}>
          {labels.map((l) => (
            <Tag key={l.id} className="bm-label-chip" style={l.colorBg ? { background: l.colorBg, color: l.colorText ?? undefined, borderColor: l.colorBg } : undefined}>{l.name}</Tag>
          ))}
          {c.subject || t("mail.noSubject")}
        </span>
        {previewText && c.snippet && <span className="bm-card-snippet">{c.snippet}</span>}
        {previewAttachments && <AttachmentChips names={c.attachmentNames} />}
      </button>
      ) : (
      <button type="button" className="bm-conv-main" onClick={onOpen} aria-current={open ? "true" : undefined}>
        <span className="bm-conv-from">
          {senders.map((s, i) => (
            <span key={i} className={s.unread ? "bm-strong" : undefined}>{i > 0 ? ", " : ""}{s.me ? t("mail.me") : s.text}</span>
          ))}
          {c.messageCount > 1 && <span className="bm-conv-count">{c.messageCount}</span>}
        </span>
        <span className="bm-conv-text">
          {labels.map((l) => (
            <Tag key={l.id} className="bm-label-chip" style={l.colorBg ? { background: l.colorBg, color: l.colorText ?? undefined, borderColor: l.colorBg } : undefined}>{l.name}</Tag>
          ))}
          <span className={unread ? "bm-strong" : undefined}>{c.subject || t("mail.noSubject")}</span>
          {previewText && c.snippet && <span className="bm-snippet"> — {c.snippet}</span>}
          {previewAttachments && <AttachmentChips names={c.attachmentNames} />}
        </span>
      </button>
      )}
      {!cards && <span className="bm-conv-time">
        {c.pinned && <PushpinFilled className="bm-pin-mark" aria-label={t("mail.pinned")} />}<PriorityMark priority={c.priority} />{c.hasAttachments && <PaperClipOutlined aria-label={t("mail.hasAttachments")} />} {time}
      </span>}
      <span className="bm-conv-hover" role="group" aria-label={t("mail.quickActions")}>
        {hoverActions.map((a) => {
          // Outlook "Customize actions": the buttons the user picked, in their order; ones that make no sense in this list are skipped.
          const b = (label: string, icon: React.ReactNode, action: MailAction) => (
            <Tooltip key={a} title={label}><Button size="small" type="text" icon={icon} aria-label={label} onClick={() => onAction(action)} /></Tooltip>
          );
          switch (a) {
            case "archive": return systemKey === "INBOX" ? b(t("mail.archive"), <InboxOutlined />, "archive") : null;
            case "trash": return systemKey !== "TRASH" ? b(t("mail.delete"), <DeleteOutlined />, "trash") : null;
            case "pin": return b(c.pinned ? t("mail.unpin") : t("mail.pin"), c.pinned ? <PushpinFilled /> : <PushpinOutlined />, c.pinned ? "unpin" : "pin");
            case "read": return b(unread ? t("mail.markRead") : t("mail.markUnread"), <MailOutlined />, unread ? "markRead" : "markUnread");
            case "flag": return b(c.starred ? t("ribbon.unflag") : t("ribbon.flag"), c.starred ? <FlagFilled className="bm-flag-on" /> : <FlagOutlined />, c.starred ? "unstar" : "star");
            case "spam": return systemKey !== "SPAM" ? b(t("mail.reportSpam"), <ExclamationCircleOutlined />, "spam") : null;
            case "snooze": return systemKey !== "SNOOZED" && systemKey !== "TRASH" && systemKey !== "SPAM"
              ? <SnoozeMenu key={a} onSnooze={onSnooze} trigger={<Tooltip title={t("snooze.title")}><Button size="small" type="text" icon={<ClockCircleOutlined />} aria-label={t("snooze.title")} /></Tooltip>} />
              : null;
            default: return null;
          }
        })}
      </span>
    </li>
    </Dropdown>
  );
}

/** Outlook's importance mark in the list: red "!" for high, a down arrow for low, nothing for normal. */
function PriorityMark({ priority }: { priority: number }) {
  const { t } = useTranslation();
  if (priority === 1) return <ExclamationOutlined className="bm-priority-high" role="img" aria-label={t("mail.importance.high")} />;
  if (priority === 5) return <ArrowDownOutlined className="bm-priority-low" role="img" aria-label={t("mail.importance.low")} />;
  return null;
}
