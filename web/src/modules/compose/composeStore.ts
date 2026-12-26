import { create } from "zustand";
import { useMailbox } from "../../store/mailbox";
import type { DraftState } from "./composeApi";

/** One compose window (PROMPT 6.4: several can be open; minimise, maximise). */
export interface ComposeWindowState {
  key: string;
  draftId: string | null;
  /** The mailbox the message belongs to (null: the person's own), whatever is opened meanwhile (BUG-539). */
  mailboxId: string | null;
  initial: DraftState | null;
  minimized: boolean;
  maximized: boolean;
  /** Taken out of the reading pane into a window of its own (Outlook "Open in a new window"). */
  floating?: boolean;
}

interface ComposeStore {
  windows: ComposeWindowState[];
  open: (w: { draftId?: string | null; initial?: DraftState | null; mailboxId?: string | null }) => void;
  close: (key: string) => void;
  update: (key: string, patch: Partial<ComposeWindowState>) => void;
}

const maxWindows = 4;

export const useCompose = create<ComposeStore>()((set) => ({
  windows: [],
  open: ({ draftId = null, initial = null, mailboxId = useMailbox.getState().mailboxId }) =>
    set((s) => {
      const existing = draftId ? s.windows.find((w) => w.draftId === draftId) : undefined;
      if (existing) return { windows: s.windows.map((w) => (w === existing ? { ...w, minimized: false } : w)) };
      const w: ComposeWindowState = { key: crypto.randomUUID(), draftId, mailboxId, initial, minimized: false, maximized: false };
      // The oldest window collapses when too many are open, like Gmail.
      const windows = [...s.windows.map((x) => ({ ...x, minimized: s.windows.length + 1 > maxWindows ? true : x.minimized })), w];
      return { windows };
    }),
  close: (key) => set((s) => ({ windows: s.windows.filter((w) => w.key !== key) })),
  update: (key, patch) => set((s) => ({ windows: s.windows.map((w) => (w.key === key ? { ...w, ...patch } : w)) })),
}));
