import { create } from "zustand";
import type { Rows } from "../modules/mail/mailApi";

/** What the ribbon acts on: the conversations checked in the list, or the one open in the reading pane. */
export interface MailTarget {
  rows: Rows;
  /** How many of them. */
  count: number;
  /** Newest message of each conversation (a follow-up task links to it). */
  messageIds: string[];
  unread: boolean;
  starred: boolean;
  pinned: boolean;
  /** Called after an action that takes the conversations out of the list (clears the selection / closes the pane). */
  leave: () => void;
}

interface MailTargets {
  list: MailTarget | null;
  thread: MailTarget | null;
  setList: (t: MailTarget | null) => void;
  setThread: (t: MailTarget | null) => void;
}

export const useMailTargets = create<MailTargets>()((set) => ({
  list: null,
  thread: null,
  setList: (list) => set({ list }),
  setThread: (thread) => set({ thread }),
}));

/** Outlook: the checked conversations win over the open one. */
export function currentTarget(s: Pick<MailTargets, "list" | "thread">): MailTarget | null {
  return s.list && s.list.count > 0 ? s.list : s.thread;
}
