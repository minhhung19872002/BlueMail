import { useEffect, useMemo, useRef, useState, lazy, Suspense } from "react";
import { PartBoundary } from "../../layout/PartBoundary";
import { useAttachmentLinks } from "../../offline/instance";
import { useNavigate } from "react-router-dom";
import { Alert, App, Button, Card, Descriptions, Dropdown, Modal, Popover, Space, Spin, Table, Tag, Tooltip, Typography, type MenuProps } from "antd";
import {
  ArrowLeftOutlined, CaretDownOutlined, CloudUploadOutlined, DeleteOutlined, FlagOutlined, DownloadOutlined, EditOutlined, ExclamationCircleOutlined, EyeOutlined, FileZipOutlined, InboxOutlined,
  MailOutlined, MoreOutlined, PaperClipOutlined, PrinterOutlined, PushpinFilled, PushpinOutlined, RollbackOutlined, ShareAltOutlined, StarFilled, StarOutlined, UsergroupAddOutlined, WarningOutlined,
} from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import type { Attachment, AuthResultsSummary, LabelSummary, ThreadMessage } from "../../api/types";
import { bytes, dateTime } from "../../format";
import { useMe, useUserFormat } from "../../session";
import { act, getBody, getOriginal, getThread, mailKeys, maxSelection, officeView, rowsOf, saveToDrive, trustImages, unsubscribe, type MailAction } from "./mailApi";
import { SnoozeMenu } from "./SnoozeMenu";
import { SweepButton } from "./Sweep";
import { QuickStepsMenu } from "./QuickSteps";
import { InviteCard } from "./InviteCard";
import { followUpDue, taskKeys, tasksApi, type FollowUp } from "../tasks/tasksApi";
import { FollowUpCustom } from "../tasks/FollowUpCustom";
import { useMailTargets } from "../../store/mailTarget";
import { useShortcuts } from "./ShortcutHost";
import { actUndoable, doneKeys, useDoneMessage } from "./undo";
import { api, ApiError } from "../../api/client";
import { authWarnings, avatarColor, domainOf, initials, isExternal, looksLike, messageDocument, senderDetails } from "./mailView";
const PdfPreview = lazy(() => import("./PdfPreview").then((m) => ({ default: m.PdfPreview })));
import { SpamReasons } from "./SpamReasons";
import { SmimeBanner, isSmimePart } from "./SmimeBanner";
import { useRecall } from "./Recall";
import { useSettings } from "../settings/settingsApi";
import { Voting } from "./Voting";
import { holds, useMyAddresses } from "./useMyAddresses";
import { baseSubject, createRulePath, ruleCriteria } from "./rules";
import { ReadReceiptBanner } from "./ReadReceipt";
import { rulesApi } from "../settings/rulesApi";
import { contactsApi } from "../contacts/contactsApi";
import { composeApi } from "../compose/composeApi";
import { useCompose } from "../compose/composeStore";
import { confidentialApi } from "./confidentialApi";
import { useOwnMailbox } from "../../store/mailbox";

interface Props {
  threadId: string;
  /** Only this message of the conversation (conversation view off): shown alone, and what the buttons act on. */
  messageId?: string | null;
  labels: LabelSummary[];
  systemKey: string | null;
  onClose: () => void;
}

/** Reading pane (PROMPT 6.3). */
export function ThreadView({ threadId, messageId: only = null, labels, systemKey, onClose: leave }: Props) {
  // An action answered after the person went on (another conversation, the calendar) closed what they had opened since.
  const shown = useRef(false);
  useEffect(() => {
    shown.current = true;
    return () => { shown.current = false; };
  }, []);
  const onClose = () => { if (shown.current) leave(); };
  const { t } = useTranslation();
  const { message, modal } = App.useApp();
  const qc = useQueryClient();
  const thread = useQuery({ queryKey: mailKeys.thread(threadId), queryFn: () => getThread(threadId) });
  const [expanded, setExpanded] = useState<Map<string, boolean>>(new Map()); // what the person opened (true) or folded (false)
  const [showOlder, setShowOlder] = useState(false);
  const { mine } = useMyAddresses();
  const own = useOwnMailbox();
  const settings = useSettings();
  const userFmt = useUserFormat();
  const navigate = useNavigate();

  const everything = thread.data?.messages ?? [];
  // Deleted messages and spam of the conversation are left out, as in every list (BUG-629): they stayed as if nothing had happened, and
  // "reply" answered them. Not in Trash and Spam themselves, nor when there is nothing else.
  const [showBinned, setShowBinned] = useState(false);
  const bins = labels.filter((l) => l.systemKey === "TRASH" || l.systemKey === "SPAM").map((l) => l.id);
  const kept = everything.filter((m) => !m.message.labelIds.some((id) => bins.includes(id)));
  const leaveOut = !only && !showBinned && systemKey !== "TRASH" && systemKey !== "SPAM" && kept.length > 0;
  const msgs = only ? everything.filter((m) => m.message.id === only) : leaveOut ? kept : everything;
  const leftOut = leaveOut ? everything.length - kept.length : 0;
  const rows = rowsOf([only ?? threadId], only !== null);
  // The latest message of the conversation that offers voting buttons (Outlook "Use voting buttons").
  const voteRequest = [...msgs].reverse().find((m) => m.message.votingOptions && m.message.votingOptions.length > 1);
  // Open by default: unread messages and the last one (PROMPT 6.3), as they were when first shown. The pane marks them read and new
  // answers arrive: each refresh after that folded what was being read.
  const shownBefore = useRef(new Set<string>()).current;
  const defaultOpen = useRef(new Set<string>()).current;
  msgs.forEach((m, i) => { if ((!m.message.seen && !shownBefore.has(m.message.id)) || i === msgs.length - 1) defaultOpen.add(m.message.id); shownBefore.add(m.message.id); });
  const isOpen = (id: string) => expanded.get(id) ?? defaultOpen.has(id);

  // Outlook "Mark as read": at once, after N seconds in the pane, when another conversation is chosen, or never.
  const markMode = settings?.markAsRead ?? "IMMEDIATE";
  const markSeconds = settings?.markAsReadSeconds ?? 5;
  // Messages of this conversation that are done: read already, marked by this pane, or marked unread by the person. What is unread
  // again after that was put there by somebody on purpose and stays (BUG-615); only mail not seen here before is marked.
  const handled = useRef({ threadId, ids: new Set<string>() });
  // ON_LEAVE: what to mark when this conversation is left (another one opens, or the pane closes).
  const onLeave = useRef<Set<string>>(new Set());
  const keepUnread = (ids: string[]) => { for (const id of ids) { handled.current.ids.add(id); onLeave.current.delete(id); } };
  const markNow = (ids: string[]) => {
    if (ids.length === 0) return;
    void act({ action: "markRead", messageIds: ids.slice(0, maxSelection) }).then(() => {
      void qc.invalidateQueries({ queryKey: mailKeys.lists });
      void qc.invalidateQueries({ queryKey: mailKeys.labels });
    }, () => undefined); // by itself, and often of a conversation just deleted: nothing to tell
  };
  useEffect(() => {
    const waiting = new Set<string>();
    onLeave.current = waiting;
    return () => markNow([...waiting]);
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [threadId]);
  const seenState = msgs.map((m) => `${m.message.id}${m.message.seen ? "+" : "-"}`).join(" ");
  useEffect(() => {
    if (!thread.data || !settings) return;
    if (handled.current.threadId !== threadId) handled.current = { threadId, ids: new Set() };
    const done = handled.current.ids;
    keepUnread(msgs.filter((m) => m.message.seen).map((m) => m.message.id));
    const fresh = msgs.map((m) => m.message.id).filter((id) => !done.has(id));
    onLeave.current.clear();
    if (fresh.length === 0 || markMode === "NEVER") return;
    if (markMode === "ON_LEAVE") {
      for (const id of fresh) onLeave.current.add(id);
      return;
    }
    const mark = () => {
      const ids = fresh.filter((id) => !done.has(id)); // not what was marked unread while the timer ran
      keepUnread(ids);
      markNow(ids);
    };
    if (markMode === "IMMEDIATE") {
      mark();
      return;
    }
    const timer = window.setTimeout(mark, markSeconds * 1000);
    return () => window.clearTimeout(timer);
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [thread.data ? threadId : null, seenState, markMode, markSeconds, !!settings]);

  const sayDone = useDoneMessage();
  const run = async (action: MailAction, close = true, snoozeUntil?: Date) => {
    if (action === "markUnread") keepUnread(msgs.map((m) => m.message.id));
    await actUndoable({ action, ...rows, snoozeUntil: snoozeUntil?.toISOString() });
    if (action === "snooze" || action === "unsnooze") await qc.invalidateQueries({ queryKey: ["snoozed"] });
    await qc.invalidateQueries({ queryKey: mailKeys.lists });
    await qc.invalidateQueries({ queryKey: mailKeys.labels });
    await qc.invalidateQueries({ queryKey: mailKeys.thread(threadId) });
    if (!close) { message.success(t("mail.done.saved")); return; }
    onClose();
    const k = doneKeys[action];
    if (k && action !== "reportPhishing") sayDone(t(k, { count: 1 }));
  };

  // An answer begun and kept as a draft is in the conversation too: "Reply" is about the last mail that was sent or received.
  const lastId = ([...msgs].reverse().find((m) => !m.message.draft) ?? msgs[msgs.length - 1])?.message.id;
  // The ribbon acts on the open conversation when nothing is checked in the list.
  const setTarget = useMailTargets((s) => s.setThread);
  const pinnedNow = thread.data?.pinned ?? false;
  const unreadNow = msgs.some((m) => !m.message.seen);
  const starredNow = msgs.some((m) => m.message.starred);
  const closeRef = useRef(onClose);
  const [customFollow, setCustomFollow] = useState(false);
  closeRef.current = onClose;
  useEffect(() => {
    if (!thread.data) return;
    setTarget({ rows, count: 1, messageIds: lastId ? [lastId] : [], unread: unreadNow, starred: starredNow, pinned: pinnedNow, leave: () => closeRef.current() });
  }, [thread.data, threadId, only, lastId, unreadNow, starredNow, pinnedNow, setTarget]);
  useEffect(() => () => setTarget(null), [setTarget]);
  const openCompose = useCompose((s) => s.open);
  const replyWith = (mode: "reply" | "replyAll" | "forward") => {
    if (lastId) void composeApi.fromMessage(lastId, mode).then((initial) => openCompose({ initial }), () => void message.error(t("errors.actionFailed")));
  };
  useShortcuts({
    back: onClose,
    close: onClose,
    reply: () => replyWith("reply"),
    replyAll: () => replyWith("replyAll"),
    forward: () => replyWith("forward"),
    nextMessage: () => { const last = [...msgs].reverse().find((m) => !isOpen(m.message.id)); if (last) setExpanded((s) => new Map(s).set(last.message.id, true)); },
    prevMessage: () => setExpanded(new Map()),
  });
  const ticked = useMailTargets((s) => s.list !== null); // the list's own shortcuts act on those
  useShortcuts({
    archive: () => void run("archive"),
    trash: () => void run("trash"),
    spam: () => void run("spam"),
    star: () => void run(msgs.some((m) => m.message.starred) ? "unstar" : "star", false),
    important: () => void run("important", false),
    notImportant: () => void run("notImportant", false),
    markRead: () => void run("markRead", false),
    markUnread: () => void run("markUnread"),
    mute: () => void run("mute"),
    snooze: () => document.querySelector<HTMLElement>(".bm-thread [data-shortcut=snooze]")?.click(),
  }, !ticked);

  if (thread.isPending) return <Spin className="bm-list-spin" />;
  if (thread.isError || !thread.data || msgs.length === 0) return <Alert type="warning" showIcon message={t("errors.loadThread")} action={<Button onClick={onClose}>{t("mail.back")}</Button>} />;

  const followUpWith = (dueDate: string | null, reminderAt: string | null) => {
    if (!lastId) return;
    void Promise.all([run("star", false), tasksApi.create({ title: null, notes: null, dueDate, important: false, completed: false, messageId: lastId, reminderAt })])
      .then(() => { void qc.invalidateQueries({ queryKey: taskKeys.all }); message.success(t("mail.followUp.done")); },
        () => void message.error(t("errors.actionFailed")));
  };
  const starred = msgs.some((m) => m.message.starred);
  const subject = only ? msgs[0]!.message.subject : thread.data.subject;
  // Unsubscribe from the newest message that offers it (List-Unsubscribe, RFC 2369 / 8058).
  const unsubscribable = [...msgs].reverse().find((m) => m.message.listUnsubscribe)?.message.id;
  const doUnsubscribe = async (messageId: string) => {
    try {
      const r = await unsubscribe(messageId);
      if (r.outcome === "OPEN_URL" && r.url) window.open(r.url, "_blank", "noopener,noreferrer");
      else message.success(t("mail.unsubscribed"));
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
    }
  };
  // Sweep needs the other party: the newest sender that is not me, and the inbox to sweep.
  const sweepSender = [...msgs].reverse().map((m) => m.message.from?.address).find((a) => a && !holds(mine, a));
  const draftsId = labels.find((l) => l.systemKey === "DRAFTS")?.id;
  const inboxLabelId = labels.find((l) => l.systemKey === "INBOX")?.id;
  const userLabelIds = new Set(msgs.flatMap((m) => m.message.labelIds));
  const chips = labels.filter((l) => l.systemKey === null && userLabelIds.has(l.id));
  const hidden = !showOlder && msgs.length > 4 ? msgs.slice(1, -2).filter((m) => !isOpen(m.message.id)) : [];
  const hiddenIds = new Set(hidden.map((m) => m.message.id));
  const newestFirst = settings?.conversationOrder === "NEWEST_FIRST";
  // Where the "older messages" button goes: at the first folded message in the order shown.
  const firstHiddenId = (newestFirst ? [...hidden].reverse() : hidden)[0]?.message.id;

  return (
    <article className="bm-thread" aria-labelledby="bm-thread-subject">
      <div className="bm-list-toolbar" role="toolbar" aria-label={t("mail.toolbar")}>
        <Tooltip title={t("mail.back")}><Button type="text" icon={<ArrowLeftOutlined className="bm-flip-rtl" />} aria-label={t("mail.back")} onClick={onClose} /></Tooltip>
        {systemKey === "INBOX" && <Tooltip title={t("mail.archive")}><Button type="text" className="bm-ribbon-dup" icon={<InboxOutlined />} aria-label={t("mail.archive")} onClick={() => void run("archive")} /></Tooltip>}
        {systemKey !== "SPAM" && <Tooltip title={t("mail.reportSpam")}><Button type="text" className="bm-ribbon-dup" icon={<ExclamationCircleOutlined />} aria-label={t("mail.reportSpam")} onClick={() => void run("spam")} /></Tooltip>}
        {systemKey === "SPAM" && <Button type="text" onClick={() => {
          // Outlook "Not Junk": back to the Inbox, and the offer to always trust the sender (safe senders).
          const sender = [...msgs].reverse().find((m) => m.message.from?.address)?.message.from?.address;
          void run("notSpam").then(() => {
            if (!sender || !own) return;
            modal.confirm({
              title: t("mail.notSpamTrust.title"), content: t("mail.notSpamTrust.body", { address: sender }),
              okText: t("mail.notSpamTrust.ok"), cancelText: t("mail.notSpamTrust.no"),
              onOk: () => rulesApi.addSafe(sender).then(() => { message.success(t("mail.safeAdded", { address: sender })); },
                (e) => { message.error(e instanceof ApiError ? e.title : t("errors.actionFailed")); }),
            });
          });
        }}>{t("mail.notSpam")}</Button>}
        {systemKey !== "TRASH" && <Tooltip title={t("mail.delete")}><Button type="text" className="bm-ribbon-dup" icon={<DeleteOutlined />} aria-label={t("mail.delete")} onClick={() => void run("trash")} /></Tooltip>}
        {systemKey === "INBOX" && sweepSender && inboxLabelId && <SweepButton sender={sweepSender} inboxLabelId={inboxLabelId} onDone={onClose} />}
        {systemKey !== "SNOOZED" && systemKey !== "TRASH" && systemKey !== "SPAM" && (
          <span className="bm-ribbon-dup"><SnoozeMenu onSnooze={(until) => void run("snooze", true, until).then(() => void message.success(t("mail.done.snoozed", { count: 1 })))} /></span>
        )}
        {systemKey === "SNOOZED" && <Button type="text" onClick={() => void run("unsnooze")}>{t("snooze.unsnooze")}</Button>}
        {unsubscribable && (
          <Button type="text" onClick={() => void doUnsubscribe(unsubscribable)}>{t("mail.unsubscribe")}</Button>
        )}
        <QuickStepsMenu rows={rows} labels={labels} onLeft={onClose} />
        <Dropdown trigger={["click"]} menu={{
          items: [...(["today", "tomorrow", "thisWeek", "nextWeek", "noDate"] as const).map((k) => ({ key: k, label: t(`mail.followUp.${k}`) })),
            { key: "custom", label: t("mail.followUp.custom") }],
          onClick: ({ key }) => {
            if (key === "custom") { setCustomFollow(true); return; }
            // Outlook "Follow Up": the message is flagged (starred) and a dated task links to it.
            const today = new Intl.DateTimeFormat("en-CA", { timeZone: userFmt.timeZone }).format(new Date());
            followUpWith(followUpDue(key as FollowUp, today), null);
          },
        }}>
          <Tooltip title={t("mail.followUp.button")}><Button type="text" className="bm-ribbon-dup" icon={<FlagOutlined />} aria-label={t("mail.followUp.button")} /></Tooltip>
        </Dropdown>
        <FollowUpCustom open={customFollow} onCancel={() => setCustomFollow(false)}
          onOk={(v) => { setCustomFollow(false); followUpWith(v.dueDate, v.reminderAt); }} />
        <Tooltip title={thread.data.pinned ? t("mail.unpin") : t("mail.pin")}>
          <Button type="text" className="bm-ribbon-dup" icon={thread.data.pinned ? <PushpinFilled /> : <PushpinOutlined />} aria-pressed={thread.data.pinned}
            aria-label={thread.data.pinned ? t("mail.unpin") : t("mail.pin")} onClick={() => void run(thread.data!.pinned ? "unpin" : "pin", false)} />
        </Tooltip>
        <Tooltip title={t("mail.markUnread")}><Button type="text" className="bm-ribbon-dup" icon={<MailOutlined />} aria-label={t("mail.markUnread")} onClick={() => void run("markUnread")} /></Tooltip>
        <Tooltip title={t("mail.print")}><Button type="text" className="bm-ribbon-dup" icon={<PrinterOutlined />} aria-label={t("mail.print")} onClick={() => window.print()} /></Tooltip>
        <Dropdown trigger={["click"]} menu={{
          items: [
            { key: "meeting", label: t("mail.replyWithMeeting") },
            ...(only ? [] : [{ key: "cleanUp", label: t("mail.cleanUp.menu") }]),
            { key: "mute", label: thread.data.muted ? t("mail.unmute") : t("mail.mute") },
            { key: "important", label: t("mail.important") },
            { key: "notImportant", label: t("mail.notImportant") },
            { key: "reportPhishing", label: t("mail.reportPhishing"), danger: true },
          ],
          onClick: ({ key }) => {
            if (key === "meeting") {
              // Outlook "Reply with Meeting": a new event titled like the conversation, everyone in it invited.
              const people = new Set<string>();
              for (const m of msgs) {
                for (const a of [m.message.from, ...m.message.to, ...m.message.cc]) {
                  if (a && !holds(mine, a.address)) people.add(a.address.toLowerCase());
                }
              }
              const title = (subject ?? "").replace(/^((re|fwd?|tr|aw|sv)\s*:\s*)+/i, "");
              navigate(`/calendar?meet=1&title=${encodeURIComponent(title)}&guests=${encodeURIComponent([...people].join(","))}`);
              return;
            }
            if (key === "cleanUp") {
              // Outlook "Clean Up Conversation": messages a later reply quotes in full go to Trash (undoable like any delete).
              void api.get<string[]>(`/api/v1/mail/threads/${threadId}/redundant`).then(async (ids) => {
                if (ids.length === 0) {
                  message.info(t("mail.cleanUp.none"));
                  return;
                }
                await actUndoable({ action: "trash", messageIds: ids });
                await qc.invalidateQueries({ queryKey: mailKeys.thread(threadId) });
                await qc.invalidateQueries({ queryKey: mailKeys.lists });
                message.success(t("mail.cleanUp.done", { count: ids.length }));
              }).catch(() => void message.error(t("errors.actionFailed")));
              return;
            }
            if (key === "reportPhishing") {
              void run("reportPhishing").then(() => void message.success(t("mail.phishingDone")));
              return;
            }
            void run(key === "mute" ? (thread.data!.muted ? "unmute" : "mute") : (key as MailAction), key === "mute");
          },
        }}>
          <Button type="text" icon={<MoreOutlined />} aria-label={t("mail.more")} />
        </Dropdown>
      </div>
      <header className="bm-thread-head">
        <Typography.Title level={4} id="bm-thread-subject" className="bm-thread-subject">
          {subject || t("mail.noSubject")}
        </Typography.Title>
        {chips.map((l) => (
          <Tag key={l.id} closable onClose={(e) => {
            e.preventDefault(); // gone when the label is, not when the server refused
            void actUndoable({ action: "removeLabel", ...rows, labelId: l.id }).then(() => {
              void qc.invalidateQueries({ queryKey: mailKeys.thread(threadId) });
              void qc.invalidateQueries({ queryKey: mailKeys.lists });
              void qc.invalidateQueries({ queryKey: mailKeys.labels });
            }, (err) => { message.error(err instanceof ApiError && err.title ? err.title : t("errors.actionFailed")); });
          }}
            style={l.colorBg ? { background: l.colorBg, color: l.colorText ?? undefined, borderColor: l.colorBg } : undefined}>{l.name}</Tag>
        ))}
        <button type="button" className="bm-icon-btn" aria-pressed={starred} aria-label={starred ? t("mail.unstar") : t("mail.star")} onClick={() => void run(starred ? "unstar" : "star", false)}>
          {starred ? <StarFilled className="bm-star-on" /> : <StarOutlined />}
        </button>
      </header>
      {leftOut > 0 && <Button size="small" type="link" onClick={() => setShowBinned(true)}>{t("mail.showBinned", { count: leftOut })}</Button>}
      {systemKey === "SCHEDULED" && msgs.length > 0 && <ScheduledBanner messageId={msgs[msgs.length - 1]!.message.id} />}
      {voteRequest && systemKey !== "SPAM" && <Voting request={voteRequest} messages={everything} />}
      {(newestFirst ? msgs.map((m, i) => ({ m, i })).reverse() : msgs.map((m, i) => ({ m, i }))).map(({ m, i }) => {
        // Outlook "Newest on top" shows the conversation upside down; the folded older messages stay one button.
        if (hiddenIds.has(m.message.id)) {
          return m.message.id === firstHiddenId ? (
            <Button key="older" className="bm-older" onClick={() => setShowOlder(true)}>{t("mail.olderMessages", { count: hidden.length })}</Button>
          ) : null;
        }
        const open = isOpen(m.message.id);
        return (
          <MessageItem
            key={m.message.id}
            m={m}
            inSpam={systemKey === "SPAM"}
            unfinished={m.message.draft && !!draftsId && m.message.labelIds.includes(draftsId)}
            open={open}
            toggle={() => setExpanded((s) => new Map(s).set(m.message.id, !open))}
            fromHere={msgs.slice(i).map((x) => x.message.id)}
            onlyOne={msgs.length === 1}
            onKeepUnread={keepUnread}
            onChanged={(close) => {
              void qc.invalidateQueries({ queryKey: mailKeys.lists });
              void qc.invalidateQueries({ queryKey: mailKeys.labels });
              void qc.invalidateQueries({ queryKey: mailKeys.thread(threadId) });
              if (close) onClose();
            }}
          />
        );
      })}
    </article>
  );
}

/** Sender details like Gmail's "show details" / Outlook's message details (PROMPT 6.3). */
function SenderDetailsTable({ m }: { m: ThreadMessage["message"] }) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const d = senderDetails(m.authResults);
  const addr = (a: { name: string | null; address: string }) => (a.name ? `${a.name} <${a.address}>` : a.address);
  const items = [
    { key: "from", label: t("mail.details.from"), children: m.from ? addr(m.from) : "—" },
    { key: "to", label: t("mail.details.to"), children: m.to.map(addr).join(", ") || "—" },
    ...(m.cc.length > 0 ? [{ key: "cc", label: t("mail.details.cc"), children: m.cc.map(addr).join(", ") }] : []),
    { key: "date", label: t("mail.details.date"), children: dateTime(m.receivedAt, fmt) },
    { key: "subject", label: t("mail.details.subject"), children: m.subject ?? "—" },
    ...(d.mailedBy ? [{ key: "mailedBy", label: t("mail.details.mailedBy"), children: d.mailedBy }] : []),
    ...(d.signedBy.length > 0 ? [{ key: "signedBy", label: t("mail.details.signedBy"), children: d.signedBy.join(", ") }] : []),
    ...(d.tls !== null ? [{ key: "tls", label: t("mail.details.security"), children: t(d.tls ? "mail.details.tls" : "mail.details.noTls") }] : []),
  ];
  return <Descriptions className="bm-details" size="small" column={1} items={items} />;
}

function MessageItem({ m, open, toggle, inSpam, unfinished, fromHere, onlyOne, onKeepUnread, onChanged }: {
  m: ThreadMessage; open: boolean; toggle: () => void; inSpam: boolean;
  /** A draft (not one that waits to be sent): it is written on, not answered. */
  unfinished: boolean;
  /** This message and the ones after it ("mark unread from here"). */
  fromHere: string[];
  onlyOne: boolean;
  /** The person marked these unread: the pane must not mark them read again. */
  onKeepUnread: (ids: string[]) => void;
  onChanged: (close: boolean) => void;
}) {
  const { t } = useTranslation();
  const me = useMe();
  const { mine } = useMyAddresses();
  const own = useOwnMailbox();
  const fmt = useUserFormat();
  const { message, modal } = App.useApp();
  const sayDone = useDoneMessage();
  const [showImages, setShowImages] = useState(false);
  const [showHtml, setShowHtml] = useState(false);
  const [original, setOriginal] = useState(false);
  const cardRef = useRef<HTMLDivElement>(null);
  const msg = m.message;
  const body = useQuery({ queryKey: mailKeys.body(msg.id, showImages, showHtml), queryFn: () => getBody(msg.id, showImages, showHtml), enabled: open });
  const qc = useQueryClient();
  const openCompose = useCompose((s) => s.open);
  const recall = useRecall();
  const navigate = useNavigate();

  const warnings = authWarnings(msg.authResults);
  const fromDomain = msg.from ? domainOf(msg.from.address) : "";
  const imitated = fromDomain ? looksLike(fromDomain, me.domains) : null;
  const external = me.externalSenderBanner && msg.from ? isExternal(msg.from.address, me.domains, msg.authResults) : false;
  // S/MIME mail: the attachments are those of the opened message, not the signature or the encrypted layer.
  const attachments = (body.data?.attachments ?? m.attachments).filter((a) => !isSmimePart(a));
  const files = attachments.filter((a) => !a.inline);
  const dangerous = attachments.some((a) => a.virusStatus === "INFECTED" || a.virusStatus === "SUSPICIOUS");

  if (!open) {
    return (
      <button type="button" className="bm-msg-collapsed" onClick={toggle}>
        <span className={msg.seen ? undefined : "bm-strong"}>{msg.from?.name || msg.from?.address || t("mail.unknownSender")}</span>
        <span className="bm-snippet">{msg.snippet}</span>
        <span className="bm-conv-time">{dateTime(msg.receivedAt, fmt)}</span>
      </button>
    );
  }

  const sender = msg.from?.address;
  const startCompose = (mode: "reply" | "replyAll" | "forward" | "forwardAttachment") =>
    void composeApi.fromMessage(msg.id, mode).then((initial) => openCompose({ initial }), () => void message.error(t("errors.actionFailed")));
  const continueDraft = () => void composeApi.byMessage(msg.id).then((d) => openCompose({ draftId: d.id }), (e) => {
    // Written over IMAP or by a colleague in a shared mailbox: there is no compose window's draft behind it, and trying again never helps.
    if (e instanceof ApiError && e.code === "draft_not_found") {
      void message.info([t("compose.draftElsewhere"), ...(holds(mine, sender) ? [t("compose.draftElsewhereCopy", { action: t("mail.resend") })] : [])].join(" "), 8);
    } else void message.error(t("errors.actionFailed"));
  });
  const more: MenuProps = {
    items: [
      // Per-message actions like Outlook's "..." on a message in a conversation.
      { key: "reply", label: t("compose.reply") },
      { key: "replyAll", label: t("compose.replyAll") },
      { key: "forward", label: t("compose.forward") },
      { key: "forwardAttachment", label: t("compose.forwardAttachment") },
      { type: "divider" },
      { key: "deleteOne", label: t("mail.deleteThisMessage") },
      { key: "unreadFromHere", label: t("mail.markUnreadFromHere") },
      ...(own ? [{ key: "toTask", label: t("tasks.addFromMail") }] : []),
      // Outlook "Recall This Message", on mail this user sent.
      ...(holds(mine, sender) ? [{ key: "recall", label: t("mail.recall.menu") }, { key: "resend", label: t("mail.resend") }] : []),
      { type: "divider" },
      { key: "print", label: t("mail.printMessage") },
      { key: "newWindow", label: t("mail.openNewWindow") },
      { key: "customize", label: t("mail.customizeActions") },
      ...(own ? [{ key: "rules", label: t("mail.rules.menu"), children: [
        ...(sender ? [{ key: "rule:from", label: t("mail.rules.fromSender", { address: sender }) }] : []),
        ...(baseSubject(msg.subject) ? [{ key: "rule:subject", label: t("mail.rules.withSubject") }] : []),
        { key: "rule:manage", label: t("mail.rules.manage") },
      ] }] : []),
      { key: "original", label: t("mail.showOriginal") },
      { key: "eml", label: <a href={m.rawUrl} download>{t("mail.downloadEml")}</a> },
      ...(sender && !holds(mine, sender) ? [
        // Outlook "Add to Outlook contacts".
        { key: "addContact", label: t("mail.addContact", { address: sender }) },
        ...(own ? [
          // Outlook Junk > "Never Block Sender".
          { key: "safe", label: t("mail.safeSender", { address: sender }) },
          { key: "safeDomain", label: t("mail.safeDomain", { domain: "@" + sender.slice(sender.lastIndexOf("@") + 1) }) },
          { key: "block", danger: true, label: t("mail.blockSender", { address: sender }) },
        ] : []),
      ] : []),
    ],
    onClick: ({ key }) => {
      if (key === "reply" || key === "replyAll" || key === "forward" || key === "forwardAttachment") startCompose(key);
      if (key === "deleteOne") {
        // Only this message goes to Trash; the rest of the conversation stays (PROMPT 6.3).
        void actUndoable({ action: "trash", messageIds: [msg.id] }).then(() => { sayDone(t("mail.done.deletedOne")); onChanged(onlyOne); },
          () => void message.error(t("errors.actionFailed")));
      }
      if (key === "unreadFromHere") {
        void actUndoable({ action: "markUnread", messageIds: fromHere }).then(() => { onKeepUnread(fromHere); onChanged(true); }, () => void message.error(t("errors.actionFailed")));
      }
      if (key === "toTask") {
        void tasksApi.fromMessage(msg.id).then(() => { void qc.invalidateQueries({ queryKey: taskKeys.all }); message.success(t("tasks.addedFromMail")); },
          () => void message.error(t("errors.actionFailed")));
      }
      if (key === "original") setOriginal(true);
      if (key === "recall") recall(msg.id);
      // Outlook "Resend This Message": a copy to edit and send again.
      if (key === "resend") void composeApi.fromMessage(msg.id, "resend").then((initial) => openCompose({ initial }), (e) => void message.error(e instanceof ApiError ? e.title : t("errors.actionFailed")));
      if (key === "print") {
        // Outlook prints the one message: the others of the conversation are hidden while printing.
        const card = cardRef.current;
        document.body.classList.add("bm-print-one");
        card?.classList.add("bm-print-target");
        const done = () => { document.body.classList.remove("bm-print-one"); card?.classList.remove("bm-print-target"); window.removeEventListener("afterprint", done); };
        window.addEventListener("afterprint", done);
        window.print();
      }
      if (key === "customize") window.location.assign("/settings#hover-actions");
      if (key === "rule:from" && sender) navigate(createRulePath(ruleCriteria("from", sender)));
      if (key === "rule:subject") navigate(createRulePath(ruleCriteria("subject", baseSubject(msg.subject))));
      if (key === "rule:manage") navigate("/settings/filters");
      if (key === "newWindow") {
        // Outlook "Open in new window": the conversation alone, in its own window.
        const url = new URL(window.location.href);
        url.searchParams.set("t", msg.threadId);
        window.open(url.toString(), "_blank", "popup,width=1000,height=800");
      }
      if (key === "addContact" && sender) {
        void (async () => {
          try {
            const existing = await contactsApi.list(sender, null, false, 1);
            if (existing.items.some((c) => c.emails.some((e) => e.value.toLowerCase() === sender.toLowerCase()))) {
              message.info(t("mail.contactExists", { address: sender }));
              return;
            }
            await contactsApi.save(null, {
              displayName: msg.from?.name || sender, emails: [{ value: sender, label: null }], phones: [], org: null, title: null, notes: null, groupIds: [],
              department: null, website: null, addresses: [], birthday: null, nickname: null, manager: null, anniversary: null,
            });
            message.success(t("mail.contactAdded", { address: sender }));
          } catch (e) {
            message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
          }
        })();
      }
      if (key === "safeDomain" && sender) {
        const domain = sender.slice(sender.lastIndexOf("@") + 1);
        void rulesApi.addSafe(domain).then(() => void message.success(t("mail.safeAdded", { address: "@" + domain })), (e) => void message.error(e instanceof ApiError ? e.title : t("errors.actionFailed")));
      }
      if (key === "safe" && sender) {
        void rulesApi.addSafe(sender).then(() => void message.success(t("mail.safeAdded", { address: sender })), (e) => void message.error(e instanceof ApiError ? e.title : t("errors.actionFailed")));
      }
      if (key === "block" && sender) {
        modal.confirm({
          title: t("mail.blockSender", { address: sender }),
          content: t("mail.blockSenderBody"),
          okButtonProps: { danger: true },
          // Outlook "Block Sender": later mail goes to Spam, and this message moves there now.
          onOk: () => rulesApi.block(sender)
            .then(() => actUndoable({ action: "spam", messageIds: [msg.id] }))
            .then(() => {
              void qc.invalidateQueries({ queryKey: mailKeys.lists });
              message.success(t("mail.blocked", { address: sender }));
            }),
        });
      }
    },
  };

  return (
    <Card ref={cardRef} className="bm-msg" size="small" variant="borderless">
      <div className="bm-msg-head">
        {msg.from && <span className="bm-avatar bm-msg-avatar" aria-hidden style={{ background: avatarColor(msg.from.address) }}>{initials(msg.from.name, msg.from.address)}</span>}
        <button type="button" className="bm-msg-from" onClick={toggle} aria-expanded>
          <span className="bm-strong">{msg.from?.name || msg.from?.address}</span>
          {msg.from?.name && <span className="bm-muted"> &lt;{msg.from.address}&gt;</span>}
        </button>
        <span className="bm-header-spacer" />
        {/* Outlook: the answers at the head of the message; the bar below a long one is a scroll away. */}
        {!unfinished && (
          <span className="bm-msg-quick">
            {([["reply", <RollbackOutlined />], ["replyAll", <UsergroupAddOutlined />], ["forward", <ShareAltOutlined className="bm-flip-rtl" />]] as const).map(([mode, icon]) => (
              <Tooltip key={mode} title={t(`compose.${mode}`)}>
                <Button type="text" size="small" icon={icon} aria-label={t(`compose.${mode}`)} onClick={() => startCompose(mode)} />
              </Tooltip>
            ))}
          </span>
        )}
        <span className="bm-conv-time">{dateTime(msg.receivedAt, fmt)}</span>
        <Dropdown menu={more} trigger={["click"]} overlayClassName="bm-msg-menu"><Button type="text" size="small" icon={<MoreOutlined />} aria-label={t("mail.more")} /></Dropdown>
      </div>
      <Typography.Text type="secondary" className="bm-msg-to">
        {t("mail.toLine", { to: [...msg.to, ...msg.cc].map((a) => a.name || a.address).join(", ") || "—" })}
        <Popover trigger="click" placement="bottomLeft" align={{ overflow: { shiftX: true, adjustY: true } }} content={<SenderDetailsTable m={msg} />}>
          <Button type="text" size="small" icon={<CaretDownOutlined />} aria-label={t("mail.details.show")} />
        </Popover>
      </Typography.Text>

      <SpamReasons report={msg.spamReport} inSpam={inSpam} />
      {body.data?.smime && <SmimeBanner s={body.data.smime} />}
      {msg.readReceiptTo && <ReadReceiptBanner m={msg} threadId={msg.threadId} inSpam={inSpam} />}
      {/* Outlook's info bar: "Please treat this as Confidential." and "This message expired on …". */}
      {msg.sensitivity && <Typography.Paragraph className="bm-importance-note" type="warning">{t(`mail.sensitivity.${msg.sensitivity}`)}</Typography.Paragraph>}
      {msg.expiresAt && (
        <Typography.Paragraph className="bm-importance-note" type={new Date(msg.expiresAt) < new Date() ? "danger" : "secondary"}>
          {t(new Date(msg.expiresAt) < new Date() ? "mail.expired" : "mail.expires", { date: dateTime(msg.expiresAt, fmt) })}
        </Typography.Paragraph>
      )}
      {msg.priority !== 3 && (
        <Typography.Paragraph className="bm-importance-note" type={msg.priority === 1 ? "danger" : "secondary"}>
          {t(msg.priority === 1 ? "mail.importance.sentHigh" : "mail.importance.sentLow")}
        </Typography.Paragraph>
      )}
      {warnings.includes("dmarc") && <Alert className="bm-banner" type="error" showIcon icon={<WarningOutlined />} message={t("mail.warn.dmarc", { domain: fromDomain })} />}
      {!warnings.includes("dmarc") && warnings.length > 0 && <Alert className="bm-banner" type="warning" showIcon message={t("mail.warn.auth")} />}
      {imitated && <Alert className="bm-banner" type="error" showIcon message={t("mail.warn.lookalike", { domain: fromDomain, ours: imitated })} />}
      {external && !imitated && <Alert className="bm-banner" type="info" showIcon message={t("mail.warn.external")} />}
      {dangerous && <Alert className="bm-banner" type="error" showIcon message={t("mail.warn.dangerousAttachment")} />}

      {files.length > 0 && (
        // As Outlook: the files above the text, then "2 attachments (140 KB)" and "Download all".
        <div className="bm-attachments" aria-label={t("mail.attachments")}>
          <Space wrap>
            {files.map((a) => <AttachmentCard key={a.partPath} a={a} threadId={msg.threadId} messageId={msg.id} />)}
          </Space>
          <div className="bm-att-summary">
            <Typography.Text type="secondary">
              {t("mail.attachSummary", { count: files.length, size: bytes(files.reduce((n, a) => n + a.size, 0), me.locale) })}
            </Typography.Text>
            {body.data?.zipUrl && (
              <Button type="link" size="small" icon={<FileZipOutlined />} href={body.data.zipUrl} className="bm-zip">{t("mail.downloadAll")}</Button>
            )}
            {files.length > 1 && <SaveToDriveButton messageId={msg.id} parts={files.filter((a) => a.virusStatus !== "INFECTED").map((a) => a.partPath)}
              label={t("mail.saveAllToDrive")} link />}
          </div>
        </div>
      )}
      {body.isPending && <div className="bm-msg-frame bm-msg-loading"><Spin /></div>}
      {/* Without this a message whose text could not be loaded looked like an empty one (BUG-604). */}
      {body.isError && (
        <Alert className="bm-banner" type="warning" showIcon message={t("errors.loadBody")}
          action={<Button size="small" onClick={() => void body.refetch()}>{t("common.retry")}</Button>} />
      )}
      {body.data?.hasRemoteImages && !body.data.remoteImagesShown && (
        <Alert className="bm-banner" type="info" message={t(body.data.smime?.mayBeAltered ? "mail.imagesBlockedEncrypted" : "mail.imagesBlocked")} action={
          !body.data.smime?.mayBeAltered && (
          <Space wrap>
            <Button size="small" onClick={() => setShowImages(true)}>{t("mail.showImages")}</Button>
            <Button size="small" onClick={() => void trustImages(msg.id).then(() => { setShowImages(true); void qc.invalidateQueries({ queryKey: ["body", msg.id] }); })}>
              {t("mail.alwaysShowImages")}
            </Button>
          </Space>
          )
        } />
      )}
      {(body.data?.calendar || attachments.some((a) => /^(text\/calendar|application\/ics)/i.test(a.contentType) || /\.ics$/i.test(a.fileName ?? ""))) && (
        <InviteCard messageId={msg.id} />
      )}
      {body.data?.convertedToText && (
        // Outlook: "We converted this message into plain text. Click here to display it as HTML."
        <Alert type="info" showIcon className="bm-mt-8" message={t("mail.plainRead.note")}
          action={<Button size="small" onClick={() => setShowHtml(true)}>{t("mail.plainRead.showHtml")}</Button>} />
      )}
      {body.data?.clipped && (
        // Gmail "[Message clipped] View entire message": the rest is in the original.
        <Alert type="info" showIcon className="bm-mt-8" message={t("mail.clipped")}
          action={<Button size="small" href={m.rawUrl} download>{t("mail.downloadEml")}</Button>} />
      )}
      {body.data?.htmlDocument ? (
        <MessageFrame html={body.data.htmlDocument} title={t("mail.messageBody")} />
      ) : (
        body.data?.text && <pre className="bm-msg-text" dir="auto">{body.data.text}</pre>
      )}

      {msg.rfcMessageId && holds(mine, sender) && <ConfidentialBanner rfcMessageId={msg.rfcMessageId} />}
      {unfinished ? (
        <Space className="bm-reply-bar">
          <Button icon={<EditOutlined />} onClick={continueDraft}>{t("compose.editDraft")}</Button>
        </Space>
      ) : <ReplyBar messageId={msg.id} />}
      {original && <OriginalModal id={msg.id} onClose={() => setOriginal(false)} />}
    </Card>
  );
}

/**
 * The sanitized document (server: HtmlSanitizer) passes DOMPurify again, then goes into an iframe sandbox without
 * allow-scripts and allow-same-origin (PROMPT 6.3). Links may open new tabs, isolated from BlueMail.
 */
export function MessageFrame({ html, title }: { html: string; title: string }) {
  const doc = useMemo(() => messageDocument(html, window.location.origin), [html]);
  return (
    <iframe
      className="bm-msg-frame"
      title={title}
      sandbox="allow-popups allow-popups-to-escape-sandbox"
      referrerPolicy="no-referrer"
      srcDoc={doc}
    />
  );
}

/** Reply / reply all / forward (PROMPT 6.3, 6.4): opens a compose window prefilled by the server. */
function ReplyBar({ messageId }: { messageId: string }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const open = useCompose((s) => s.open);
  const start = (mode: "reply" | "replyAll" | "forward") =>
    void composeApi.fromMessage(messageId, mode).then((initial) => open({ initial }), () => void message.error(t("errors.actionFailed")));
  return (
    <Space className="bm-reply-bar" wrap>
      <Button icon={<RollbackOutlined />} onClick={() => start("reply")}>{t("compose.reply")}</Button>
      <Button icon={<RollbackOutlined />} onClick={() => start("replyAll")}>{t("compose.replyAll")}</Button>
      <Button icon={<ShareAltOutlined className="bm-flip-rtl" />} onClick={() => start("forward")}>{t("compose.forward")}</Button>
    </Space>
  );
}

/** In "Scheduled": when it will go, and a way to stop it (it goes back to Drafts and opens in the editor). */
/** A confidential message I sent (Phase 12): until when it can be opened, who opened it, withdraw or restore access. */
function ConfidentialBanner({ rfcMessageId }: { rfcMessageId: string }) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const qc = useQueryClient();
  const q = useQuery({ queryKey: ["confidential-status", rfcMessageId], queryFn: () => confidentialApi.status(rfcMessageId) });
  if (!q.data) return null;
  const s = q.data;
  const opened = s.recipients.filter((r) => r.opens > 0).map((r) => r.address);
  const toggle = () => void confidentialApi.setRevoked(s.id, !s.revokedAt).then(() => qc.invalidateQueries({ queryKey: ["confidential-status", rfcMessageId] }));
  return (
    <Alert className="bm-banner" type={s.revokedAt ? "warning" : "info"} showIcon
      message={s.revokedAt ? t("confidential.revoked") : t("confidential.sentUntil", { when: dateTime(s.expiresAt, fmt) })}
      description={opened.length > 0 ? t("confidential.openedBy", { list: opened.join(", ") }) : t("confidential.notOpened")}
      action={<Button size="small" onClick={toggle}>{s.revokedAt ? t("confidential.restore") : t("confidential.revoke")}</Button>} />
  );
}

function ScheduledBanner({ messageId }: { messageId: string }) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const qc = useQueryClient();
  const open = useCompose((s) => s.open);
  const q = useQuery({
    queryKey: ["scheduled", messageId],
    queryFn: async () => {
      const draft = await composeApi.byMessage(messageId);
      const pending = await composeApi.pending();
      return pending.find((p) => p.draftId === draft.id) ?? null;
    },
  });
  if (!q.data) return null;
  return (
    <Alert className="bm-banner" type="info" showIcon message={t("compose.scheduledFor", { when: dateTime(q.data.sendAt, fmt) })}
      action={<Button size="small" onClick={() => void composeApi.cancel(q.data!.id).then(async (draftId) => {
        await qc.invalidateQueries({ queryKey: mailKeys.lists });
        await qc.invalidateQueries({ queryKey: mailKeys.labels });
        open({ draftId });
      })}>{t("compose.cancelSchedule")}</Button>} />
  );
}

/** An Office attachment shown read-only by BlueOffice: the form posts the WOPI token into the frame (docs/16). */
function OfficePreview({ messageId, part, title }: { messageId: string; part: string; title: string }) {
  const { t } = useTranslation();
  const form = useRef<HTMLFormElement>(null);
  const frame = `bm-office-${messageId}-${part}`.replace(/[^\w-]/g, "_");
  const q = useQuery({ queryKey: ["office-view", messageId, part], queryFn: () => officeView(messageId, part), gcTime: 0, staleTime: 0, retry: false });
  useEffect(() => {
    if (q.data) form.current?.submit();
  }, [q.data]);
  if (q.isError) return <Alert type="warning" showIcon message={t("mail.officeViewUnavailable")} />;
  if (!q.data) return <Spin />;
  return (
    <>
      <form ref={form} method="post" action={q.data.actionUrl} target={frame} className="bm-hidden">
        <input type="hidden" name="access_token" value={q.data.accessToken} />
        <input type="hidden" name="access_token_ttl" value={String(q.data.accessTokenTtl)} />
      </form>
      <iframe name={frame} title={title} className="bm-preview-office" />
    </>
  );
}

/** "Save to BlueDrive" (docs/16 D1): shown only when the server has BlueDrive and the browser is online. */
function SaveToDriveButton({ messageId, parts, label, link }: { messageId: string; parts: string[]; label: string; link?: boolean }) {
  const { t } = useTranslation();
  const me = useMe();
  const { message } = App.useApp();
  const [busy, setBusy] = useState(false);
  if (!me.driveSave || !navigator.onLine || parts.length === 0) return null;
  const save = async () => {
    setBusy(true);
    try {
      const r = await saveToDrive(messageId, parts);
      message.success(<span>{t("mail.savedToDrive", { count: r.files.length })}{" "}
        <a href={r.folderUrl} target="_blank" rel="noopener noreferrer">{t("mail.openDriveFolder")}</a></span>);
    } catch (e) {
      message.error(e instanceof ApiError && e.title ? e.title : t("errors.actionFailed"));
    } finally {
      setBusy(false);
    }
  };
  return <Button type={link ? "link" : "default"} size="small" icon={<CloudUploadOutlined />} loading={busy} onClick={() => void save()}
    className="bm-save-drive">{label}</Button>;
}

function AttachmentCard({ a, threadId, messageId }: { a: Attachment; threadId: string; messageId: string }) {
  const { t } = useTranslation();
  const me = useMe();
  const [preview, setPreview] = useState(false);
  const [office, setOffice] = useState(false);
  // Offline mail (D32): kept once opened; offline only those links work.
  const links = useAttachmentLinks(a, threadId);
  const infected = a.virusStatus === "INFECTED";
  return (
    <Card size="small" className={`bm-att-card${infected ? " bm-att-infected" : ""}`}>
      <Space direction="vertical" size={2}>
        <Typography.Text strong ellipsis={{ tooltip: a.fileName }} className="bm-att-name"><PaperClipOutlined /> {a.fileName || t("mail.unnamedFile")}</Typography.Text>
        <Typography.Text type="secondary">{bytes(a.size, me.locale)}</Typography.Text>
        {infected ? (
          <Typography.Text type="danger">{t("mail.attachmentInfected")}</Typography.Text>
        ) : (
          <Space wrap size={4}>
            {links.view && <Button size="small" icon={<EyeOutlined />} onClick={() => { links.remember(); setPreview(true); }}>{t("mail.view")}</Button>}
            {!links.view && a.officeView && navigator.onLine && (
              <Button size="small" icon={<EyeOutlined />} onClick={() => setOffice(true)}>{t("mail.view")}</Button>
            )}
            {links.download && <Button size="small" icon={<DownloadOutlined />} href={links.download} download={a.fileName ?? true}
              onClick={links.remember}>{t("mail.download")}</Button>}
            <SaveToDriveButton messageId={messageId} parts={[a.partPath]} label={t("mail.saveToDrive")} />
            {!links.view && !links.download && <Typography.Text type="secondary">{t("offline.attachmentNotKept")}</Typography.Text>}
          </Space>
        )}
        {a.virusStatus === "SUSPICIOUS" && <Typography.Text type="warning">{t("mail.attachmentSuspicious")}</Typography.Text>}
      </Space>
      {office && (
        <Modal open title={a.fileName} footer={null} width="min(1200px, 98vw)" onCancel={() => setOffice(false)} destroyOnHidden>
          <OfficePreview messageId={messageId} part={a.partPath} title={a.fileName ?? ""} />
        </Modal>
      )}
      {preview && links.view && (
        <Modal open title={a.fileName} footer={null} width="min(960px, 96vw)" onCancel={() => setPreview(false)} destroyOnHidden>
          {a.contentType.startsWith("image/") && <img className="bm-preview-img" src={links.view} alt={a.fileName ?? ""} />}
          {a.contentType === "application/pdf" && <PartBoundary><Suspense fallback={<Spin />}><PdfPreview url={links.view} /></Suspense></PartBoundary>}
          {a.contentType === "text/plain" && <iframe className="bm-preview-text" title={a.fileName ?? ""} sandbox="" src={links.view} />}
        </Modal>
      )}
    </Card>
  );
}

function OriginalModal({ id, onClose }: { id: string; onClose: () => void }) {
  const { t } = useTranslation();
  const q = useQuery({ queryKey: ["original", id], queryFn: () => getOriginal(id) });
  let auth: AuthResultsSummary | null = null;
  try {
    auth = q.data?.authResults ? (JSON.parse(q.data.authResults) as AuthResultsSummary) : null;
  } catch {
    auth = null;
  }
  const rows = auth ? [
    { key: "spf", check: "SPF", result: auth.spf ?? "none", detail: "" },
    ...(auth.dkim ?? []).map((d, i) => ({ key: `dkim${i}`, check: "DKIM", result: d.result, detail: d.domain ?? "" })),
    { key: "dmarc", check: "DMARC", result: auth.dmarc ?? "none", detail: auth.fromDomain ?? "" },
    { key: "arc", check: "ARC", result: auth.arc ?? "none", detail: "" },
  ] : [];
  return (
    <Modal open title={t("mail.showOriginal")} footer={q.data && <Button icon={<DownloadOutlined />} href={q.data.rawUrl}>{t("mail.downloadEml")}</Button>}
      width="min(1000px, 96vw)" onCancel={onClose}>
      {q.isPending && <Spin />}
      {auth && (
        <Table size="small" pagination={false} rowKey="key" dataSource={rows} columns={[
          { title: t("mail.check"), dataIndex: "check" },
          { title: t("mail.result"), dataIndex: "result", render: (r: string) => <Tag color={r === "pass" ? "success" : r === "none" ? "default" : "error"}>{r}</Tag> },
          { title: t("mail.detail"), dataIndex: "detail" },
        ]} />
      )}
      {q.data && (
        <>
          <Descriptions size="small" column={1} items={[{ key: "size", label: t("mail.size"), children: q.data.size }]} />
          <pre className="bm-original" dir="ltr">{q.data.headers}</pre>
        </>
      )}
    </Modal>
  );
}
