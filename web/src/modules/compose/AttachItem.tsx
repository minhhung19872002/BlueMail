import { useState } from "react";
import { Empty, Input, List, Modal, Typography } from "antd";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { getThread, listConversations } from "../mail/mailApi";
import type { DraftAttachment } from "./composeApi";

/** A file name for a message attached as .eml: its subject, without characters file systems refuse. */
export function emlName(subject: string | null): string {
  const base = (subject ?? "").replace(/[\\/:*?"<>|\u0000-\u001f]/g, " ").replace(/\s+/g, " ").trim().slice(0, 120);
  return (base || "message") + ".eml";
}

/**
 * Outlook "Attach Item › Outlook Item": search the mailbox and attach a message as it was received (message/rfc822);
 * the server reads it from the sender's own mailbox when sending.
 */
export function AttachItem({ open, onClose, onPick }: { open: boolean; onClose: () => void; onPick: (a: DraftAttachment) => void }) {
  const { t } = useTranslation();
  const [q, setQ] = useState("");
  const [busy, setBusy] = useState<string | null>(null);
  const found = useQuery({
    queryKey: ["attach-item", q],
    queryFn: () => listConversations({ labelId: null, q: q.trim() || undefined }, null, 20, false),
    enabled: open,
  });
  const pick = async (threadId: string, messageId: string, subject: string | null) => {
    setBusy(messageId);
    try {
      const thread = await getThread(threadId);
      const size = thread.messages.find((m) => m.message.id === messageId)?.message.size ?? 0;
      onPick({ kind: "message", uploadId: null, messageId, partPath: null, fileName: emlName(subject), contentType: "message/rfc822", size, inline: false });
      onClose();
    } finally {
      setBusy(null);
    }
  };
  return (
    <Modal open={open} title={t("compose.attachItem.title")} onCancel={onClose} footer={null} destroyOnHidden width="min(560px, 96vw)">
      <Input.Search allowClear autoFocus placeholder={t("compose.attachItem.search")} aria-label={t("compose.attachItem.search")} onSearch={setQ} />
      {found.data && found.data.items.length === 0 && <Empty description={t("compose.attachItem.none")} />}
      <List className="bm-attach-item-list" loading={found.isFetching} dataSource={found.data?.items ?? []} renderItem={(c) => (
        <List.Item>
          <button type="button" className="bm-link-button bm-full" disabled={busy !== null} onClick={() => void pick(c.threadId, c.latestMessageId, c.subject)}
            aria-label={t("compose.attachItem.pick", { subject: c.subject ?? t("mail.noSubject") })}>
            <Typography.Text strong ellipsis dir="auto">{c.subject ?? t("mail.noSubject")}</Typography.Text>
            <br />
            <Typography.Text type="secondary" ellipsis dir="auto">{c.participants.map((p) => p.name || p.address).join(", ")} · {c.snippet}</Typography.Text>
          </button>
        </List.Item>
      )} />
    </Modal>
  );
}
