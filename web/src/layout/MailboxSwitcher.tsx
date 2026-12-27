import { useEffect } from "react";
import { Select } from "antd";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { useNavigate, useSearchParams } from "react-router-dom";
import { api } from "../api/client";
import { ofOneMailbox, useMailbox } from "../store/mailbox";

export interface MyMailbox {
  id: string;
  email: string;
  name: string;
  /** "delegated": a colleague's own mailbox an administrator gave access to. */
  kind: "own" | "shared" | "delegated";
  canSendAs: boolean;
  canSendOnBehalf: boolean;
}

/** Switches the mail views between the user's mailbox and the shared mailboxes and colleagues' mailboxes they were granted (Outlook: folder pane). */
export function MailboxSwitcher({ collapsed }: { collapsed: boolean }) {
  const { t } = useTranslation();
  const qc = useQueryClient();
  const navigate = useNavigate();
  const { mailboxId, setMailbox } = useMailbox();
  const boxes = useQuery({ queryKey: ["myMailboxes"], queryFn: () => api.get<MyMailbox[]>("/api/v1/mail/mailboxes"), staleTime: 300_000 });
  const list = boxes.data ?? [];
  // A grant that was withdrawn: back to the own mailbox.
  const withdrawn = boxes.isSuccess && mailboxId !== null && !list.some((b) => b.id === mailboxId);
  useEffect(() => {
    if (withdrawn) setMailbox(null);
  }, [withdrawn, setMailbox]);
  const own = list.find((b) => b.kind === "own");
  const choose = (id: string | null) => {
    setMailbox(id === own?.id ? null : id);
    // Everything cached belongs to the previous mailbox.
    const predicate = (q: { queryKey: readonly unknown[] }) => ofOneMailbox(q.queryKey);
    qc.removeQueries({ type: "inactive", predicate });
    void qc.resetQueries({ type: "active", predicate });
    navigate("/mail/inbox");
  };
  // A link to one mailbox, "/mail/inbox?mailbox=team@…" (a group's page in BlueAdmin). One the person may not open leaves them where they are.
  const [params, setParams] = useSearchParams();
  const asked = params.get("mailbox");
  useEffect(() => {
    if (asked === null || !boxes.isSuccess) return;
    const box = list.find((b) => b.email.toLowerCase() === asked.toLowerCase());
    if (box) choose(box.id);
    else setParams((p) => { p.delete("mailbox"); return p; }, { replace: true });
  // Once per link.
  }, [asked, boxes.isSuccess]);
  if (list.length < 2 || collapsed) return null;
  return (
    <div className="bm-mailbox-switch">
      <Select aria-label={t("nav.mailbox")} value={mailboxId ?? own?.id} popupMatchSelectWidth={false} style={{ inlineSize: "100%" }}
        options={list.map((b) => ({ value: b.id, label: b.kind === "own" ? b.email : `${b.name} <${b.email}>` }))}
        onChange={choose} />
    </div>
  );
}
