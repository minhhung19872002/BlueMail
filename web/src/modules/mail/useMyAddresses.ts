import { useMemo } from "react";
import { useQuery } from "@tanstack/react-query";
import { api } from "../../api/client";
import type { MyMailbox } from "../../layout/MailboxSwitcher";
import { useMe } from "../../session";
import { useMailbox } from "../../store/mailbox";
import { composeApi } from "../compose/composeApi";

export const holds = (addresses: readonly string[], a: string | null | undefined): boolean => !!a && addresses.some((x) => x.toLowerCase() === a.toLowerCase());

export interface MyAddresses {
  /** The person's main address and aliases, and that of the open shared mailbox. */
  mine: string[];
  /** Those the open mailbox itself writes as: the shared mailbox's alone when one is open. */
  mailbox: string[];
  /** Whether the lists behind it have been read (until then only the main address is known). */
  ready: boolean;
}

/**
 * Whose mail is "mine" in the open mailbox. By the main address alone, mail sent from an alias or a shared mailbox passed for a
 * stranger's: no Recall, and Sweep and Block offered against oneself (BUG-679, BUG-681).
 */
export function useMyAddresses(): MyAddresses {
  const me = useMe();
  const mailboxId = useMailbox((s) => s.mailboxId);
  const boxes = useQuery({ queryKey: ["myMailboxes"], queryFn: () => api.get<MyMailbox[]>("/api/v1/mail/mailboxes"), staleTime: 300_000, enabled: !!mailboxId });
  const options = useQuery({ queryKey: ["fromOptions", mailboxId], queryFn: composeApi.fromOptions, staleTime: 300_000 });
  return useMemo(() => {
    const personal = [me.email, ...(options.data ?? []).filter((o) => o.kind === "alias").map((o) => o.address)];
    const shared = (boxes.data ?? []).filter((b) => b.id === mailboxId).map((b) => b.email);
    return { mine: [...shared, ...personal], mailbox: mailboxId ? shared : personal, ready: !options.isPending && !(mailboxId && boxes.isPending) };
  }, [me.email, mailboxId, options.data, options.isPending, boxes.data, boxes.isPending]);
}
