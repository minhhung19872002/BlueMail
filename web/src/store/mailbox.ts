import { create } from "zustand";
import { persist, createJSONStorage } from "zustand/middleware";

/**
 * The mailbox the mail views work on: null = the user's own, else a shared mailbox they were granted. Kept per browser
 * tab (sessionStorage), so two tabs can show two mailboxes.
 */
interface MailboxState {
  mailboxId: string | null;
  setMailbox: (id: string | null) => void;
}

export const useMailbox = create<MailboxState>()(
  persist((set) => ({ mailboxId: null, setMailbox: (mailboxId) => set({ mailboxId }) }), {
    name: "bm-mailbox",
    storage: createJSONStorage(() => sessionStorage),
  }),
);

/**
 * Whether the person's own mailbox is open. Filters, blocked and safe senders and tasks belong to it alone: offered on mail of a shared
 * mailbox they changed the person's own instead, and nobody was told (BUG-683).
 */
export const useOwnMailbox = (): boolean => useMailbox((s) => s.mailboxId === null);

/** Paths that act on "the mailbox" and so carry the chosen one; signed content URLs and the mailbox list do not. */
const scoped = /^\/api\/v1\/mail\/(?!mailboxes|p\/|img\/)/;

/** What was read for every mailbox alike, or carries its mailbox in the key; the rest belongs to the mailbox that was open. */
const anyMailbox = new Set(["me", "myMailboxes", "settings", "signatures", "templates", "fromOptions"]);

/**
 * Whether cached data goes when another mailbox opens (BUG-539). Everything not known to be common goes: the automatic reply of one
 * mailbox stayed in its form for the next one, and "Save" wrote it there.
 */
export const ofOneMailbox = (queryKey: readonly unknown[]): boolean => !anyMailbox.has(String(queryKey[0]));

/** Adds ?mailboxId= to a mail API path when a shared mailbox is open (or the one given; null: the person's own). */
export function withMailbox(path: string, mailboxId: string | null = useMailbox.getState().mailboxId): string {
  if (!mailboxId || !scoped.test(path) || /[?&]mailboxId=/.test(path)) return path;
  return path + (path.includes("?") ? "&" : "?") + "mailboxId=" + encodeURIComponent(mailboxId);
}
