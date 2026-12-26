import { App, Button, Dropdown, Empty, Progress, Spin, Table, Typography } from "antd";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { useNavigate } from "react-router-dom";
import { api, ApiError } from "../../api/client";
import { getBulkJob, mailKeys, startBulkJob, type BulkJob } from "../mail/mailApi";
import { bytes, number } from "../../format";
import { useMe } from "../../session";
import { rowOpener } from "../../rowOpener";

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
  const { message, modal } = App.useApp();
  const qc = useQueryClient();
  const q = useQuery({ queryKey: ["storage"], queryFn: () => api.get<Storage>("/api/v1/mail/storage") });
  // The job runs on for a while: read again when it was started, the sizes were still the old ones, and stayed so.
  const whenMoved = async (job: BulkJob) => {
    while (job.status === "QUEUED" || job.status === "RUNNING") {
      await new Promise((r) => window.setTimeout(r, 1500));
      job = await getBulkJob(job.id);
    }
    if (job.status === "FAILED") message.error(t("mail.bulk.failed", { done: job.done, total: job.total }));
    for (const queryKey of [["storage"], mailKeys.lists, mailKeys.labels]) void qc.invalidateQueries({ queryKey });
  };
  // Outlook Storage "Delete older than…": a background job moves the folder's older mail to Trash (it can still be restored).
  const cleanOlder = (f: FolderUsage, period: string) => modal.confirm({
    title: t("storage.cleanTitle", { folder: folderName(f) }),
    content: t("storage.cleanBody", { period: t(`storage.period.${period}`) }),
    okText: t("storage.cleanOk"), okButtonProps: { danger: true },
    onOk: () => startBulkJob({ action: "trash", scopeLabelId: f.labelId, query: `older_than:${period}`, messagesOnly: true }).then(
      (job) => { message.success(t("storage.cleanStarted")); void whenMoved(job).catch(() => undefined); },
      (e) => { message.error(e instanceof ApiError ? e.title : t("errors.actionFailed")); }),
  });
  if (q.isPending) return <Spin className="bm-list-spin" />;
  if (!q.data) return <Empty />;
  const s = q.data;
  // Inbox tabs (CATEGORY_*) are named like the tabs; other system folders by their own key.
  const folderName = (f: FolderUsage) => {
    if (!f.systemKey) return f.name;
    if (f.systemKey.startsWith("CATEGORY_")) return `${t("labels.inbox")} › ${t(`filters.cat.${f.systemKey.slice("CATEGORY_".length)}`, { defaultValue: f.name })}`;
    return t(`labels.${f.systemKey.toLowerCase()}`, { defaultValue: f.name });
  };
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
          { title: t("storage.messages"), render: (_, f) => number(f.messages, me.locale), align: "end" },
          { title: t("storage.size"), render: (_, f) => bytes(f.bytes, me.locale), align: "end" },
          { title: "", render: (_, f) => f.systemKey === "TRASH" ? null : (
            <Dropdown trigger={["click"]} menu={{ items: ["3m", "6m", "1y", "2y"].map((p) => ({ key: p, label: t(`storage.period.${p}`) })), onClick: ({ key }) => cleanOlder(f, key) }}>
              <Button size="small" aria-label={t("storage.clean", { folder: folderName(f) })}>{t("storage.cleanShort")}</Button>
            </Dropdown>
          ) },
        ]} />
      <Typography.Title level={5} className="bm-mt-8">{t("storage.largest")}</Typography.Title>
      <Button onClick={() => navigate(`/mail/search?q=${encodeURIComponent("larger:5M")}`)}>{t("storage.findLarge")}</Button>
      <Table<LargeMessage> rowKey="messageId" size="small" pagination={false} dataSource={s.largest} scroll={{ x: true }} className="bm-mt-8"
        onRow={(m) => rowOpener(() => navigate(`/mail/all?t=${m.threadId}`))}
        columns={[
          { title: t("storage.subject"), render: (_, m) => <span dir="auto" className="bm-table-text">{m.subject ?? t("mail.noSubject")}</span> },
          { title: t("storage.from"), render: (_, m) => <span dir="auto">{m.from ?? ""}</span> },
          { title: t("storage.size"), render: (_, m) => bytes(m.size, me.locale), align: "end" },
        ]} />
    </section>
  );
}
