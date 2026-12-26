import { useCallback, useEffect } from "react";
import { App, Button } from "antd";
import { useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { create } from "zustand";
import { ApiError } from "../../api/client";
import { useMailbox } from "../../store/mailbox";
import { act, mailKeys, type ActionRequest, type MailAction } from "./mailApi";
import { useShortcuts } from "./ShortcutHost";
import { isTyping } from "./shortcuts";

/** What takes an action back; a missing one cannot be taken back (deleted forever, reported as phishing). */
const inverse: Partial<Record<MailAction, MailAction>> = {
  archive: "moveToInbox", trash: "untrash", spam: "notSpam", markRead: "markUnread", markUnread: "markRead", star: "unstar", unstar: "star",
  important: "notImportant", notImportant: "important", mute: "unmute", snooze: "unsnooze", pin: "unpin", unpin: "pin",
};

/** The request that takes this one back, or null. */
export function inverseOf(r: ActionRequest): ActionRequest | null {
  const rows = { threadIds: r.threadIds, messageIds: r.messageIds };
  // Moved from a list to a label: back to that list. From "All mail" or a search there is no one place it came from.
  if (r.action === "moveTo") return r.labelId && r.fromLabelId ? { action: "moveTo", ...rows, labelId: r.fromLabelId, fromLabelId: r.labelId } : null;
  if (r.action === "addLabel" || r.action === "removeLabel")
    return r.labelId ? { action: r.action === "addLabel" ? "removeLabel" : "addLabel", ...rows, labelId: r.labelId } : null;
  const back = inverse[r.action];
  return back ? { action: back, ...rows } : null;
}

/** What is said when an action is done; the ones not here show in the row itself. */
export const doneKeys: Partial<Record<MailAction, string>> = {
  archive: "mail.done.archived", trash: "mail.done.trashed", spam: "mail.done.spam", deleteForever: "mail.done.deleted", moveTo: "mail.done.moved",
  untrash: "mail.done.restored", notSpam: "mail.done.restored", snooze: "mail.done.snoozed", unsnooze: "mail.done.unsnoozed", reportPhishing: "mail.phishingDone",
};

/** What dropping messages on a list of the folder pane does. Starred and Important mark them: they stay where they are (BUG-1023). */
export function dropAction(onto: string | null | undefined, from: string | null | undefined): MailAction {
  switch (onto) {
    case "STARRED": return "star";
    case "IMPORTANT": return "important";
    case "TRASH": return "trash";
    case "SPAM": return "spam";
    case "INBOX": return from === "SPAM" ? "notSpam" : from === "TRASH" ? "untrash" : "moveToInbox";
    default: return "addLabel";
  }
}

interface UndoState {
  /** The request that takes the last action back, and the mailbox it was done in. */
  back: { request: ActionRequest; mailboxId: string | null } | null;
  /** The start order of the action {@link back} is about: one that began earlier and ended later does not replace it. */
  order: number;
}

export const useUndo = create<UndoState>()(() => ({ back: null, order: 0 }));

let started = 0;

/** Does what the person asked for and remembers how to take it back (Outlook's Undo). An action that failed changes nothing here. */
export async function actUndoable(request: ActionRequest): Promise<void> {
  const order = ++started;
  const mailboxId = useMailbox.getState().mailboxId;
  await act(request);
  const back = inverseOf(request);
  if (order > useUndo.getState().order) useUndo.setState({ order, back: back && { request: back, mailboxId } });
}

/** After something that cannot be taken back, such as a background job: Undo must not reach for what was before it. */
export const forgetUndo = () => useUndo.setState({ order: ++started, back: null });

/** Whether there is something to take back in the mailbox that is open, and the command that does it (once). */
export function useUndoCommand(): { can: boolean; undo: () => void } {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const mailboxId = useMailbox((s) => s.mailboxId);
  const can = useUndo((s) => s.back !== null && s.back.mailboxId === mailboxId);
  const undo = useCallback(() => {
    const { back, order } = useUndo.getState();
    if (!back || back.mailboxId !== useMailbox.getState().mailboxId) return;
    useUndo.setState({ back: null });
    void act(back.request).then(async () => {
      message.success(t("mail.undo.done"));
      await qc.invalidateQueries({ queryKey: mailKeys.lists });
      await qc.invalidateQueries({ queryKey: mailKeys.labels });
      await qc.invalidateQueries({ queryKey: ["thread"] });
      await qc.invalidateQueries({ queryKey: ["snoozed"] });
    }).catch((e: unknown) => {
      // Not taken back: it can be tried again, unless something else was done meanwhile.
      if (useUndo.getState().order === order) useUndo.setState({ back });
      message.error(e instanceof ApiError && e.title ? e.title : t("errors.actionFailed"));
    });
  }, [message, qc, t]);
  return { can, undo };
}

/** "Moved to Trash. Undo": phones have neither the ribbon nor Ctrl+Z. */
export function useDoneMessage(): (text: string) => void {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const { undo } = useUndoCommand();
  return useCallback((text: string) => {
    if (!useUndo.getState().back) { void message.success(text); return; }
    const key = `done-${started}`;
    void message.success({ key, duration: 5, content: (
      <><span>{text}</span> <Button type="link" size="small" onClick={() => { message.destroy(key); undo(); }}>{t("ribbon.undo")}</Button></>
    ) });
  }, [message, t, undo]);
}

/** Outlook's Ctrl+Z over mail (always on, unlike the one-letter shortcuts), and the "undo" command of the ribbon and of "z". */
export function UndoHost({ enabled }: { enabled: boolean }) {
  const { undo } = useUndoCommand();
  useShortcuts({ undo }, enabled);
  useEffect(() => {
    if (!enabled) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key.toLowerCase() !== "z" || !(e.ctrlKey || e.metaKey) || e.altKey || e.shiftKey || e.defaultPrevented || isTyping(e.target)) return;
      if (!useUndo.getState().back) return;
      e.preventDefault();
      undo();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [enabled, undo]);
  return null;
}
