import { Button, Empty, Progress, Spin, Table, Typography } from "antd";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { useNavigate } from "react-router-dom";
import { api } from "../../api/client";
import { bytes } from "../../format";
import { useMe } from "../../session";

interface FolderUsage {
  labelId: string;
  name: string;
  systemKey: string | null;
  bytes: number;
  messages: number;
}

interface LargeMessage {
  messageId: string;
  threadId: string;
  subject: string | null;
  from: string | null;
  size: number;
  receivedAt: string;
}

interface Storage {
  usedBytes: number;
  quotaBytes: number;
  folders: FolderUsage[];
  largest: LargeMessage[];
}

/** Outlook "Storage": what takes the space (folders, largest messages) and a way to the mail to clean up. */
export function StoragePage() {
  const { t } = useTranslation();
  const me = useMe();
  const navigate = useNavigate();
  const q = useQuery({ queryKey: ["storage"], queryFn: () => api.get<Storage>("/api/v1/mail/storage") });
  if (q.isPending) return <Spin className="bm-list-spin" />;
  if (!q.data) return <Empty />;
  const s = q.data;
  const folderName = (f: FolderUsage) => (f.systemKey ? t(`labels.${f.systemKey.toLowerCase()}`, { defaultValue: f.name }) : f.name);
  return (
    <section aria-labelledby="storage-title" className="bm-settings-form">
      <Typography.Title level={4} id="storage-title">{t("storage.title")}</Typography.Title>
      {s.quotaBytes > 0 && (
        <>
          <Progress percent={Math.min(100, Math.round((s.usedBytes / s.quotaBytes) * 100))} aria-label={t("storage.tooltip")} />
          <Typography.Paragraph type="secondary">{t("storage.usedOf", { used: bytes(s.usedBytes, me.locale), quota: bytes(s.quotaBytes, me.locale) })}</Typography.Paragraph>
        </>
      )}
      <Typography.Title level={5}>{t("storage.folders")}</Typography.Title>
      <Table<FolderUsage> rowKey="labelId" size="small" pagination={false} dataSource={s.folders} scroll={{ x: true }}
        columns={[
          { title: t("storage.folder"), render: (_, f) => <span dir="auto">{folderName(f)}</span> },
          { title: t("storage.messages"), dataIndex: "messages", align: "end" },
          { title: t("storage.size"), render: (_, f) => bytes(f.bytes, me.locale), align: "end" },
        ]} />
      <Typography.Title level={5} className="bm-mt-8">{t("storage.largest")}</Typography.Title>
      <Button onClick={() => navigate(`/mail/search?q=${encodeURIComponent("larger:5M")}`)}>{t("storage.findLarge")}</Button>
      <Table<LargeMessage> rowKey="messageId" size="small" pagination={false} dataSource={s.largest} scroll={{ x: true }} className="bm-mt-8"
        onRow={(m) => ({ onClick: () => navigate(`/mail/all?t=${m.threadId}`), style: { cursor: "pointer" } })}
        columns={[
          { title: t("storage.subject"), render: (_, m) => <span dir="auto">{m.subject ?? t("mail.noSubject")}</span> },
          { title: t("storage.from"), render: (_, m) => <span dir="auto">{m.from ?? ""}</span> },
          { title: t("storage.size"), render: (_, m) => bytes(m.size, me.locale), align: "end" },
        ]} />
    </section>
  );
}
