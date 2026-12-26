import { useState } from "react";
import { Alert, App, Button, Checkbox, DatePicker, Descriptions, Drawer, Form, Input, Modal, Popconfirm, Radio, Select, Space, Table, Tag, Typography, Upload } from "antd";
import { CheckCircleOutlined, CloseCircleOutlined, DownloadOutlined, PlusOutlined, ReloadOutlined, UploadOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import type { TFunction } from "i18next";
import dayjs from "dayjs";
import { api, ApiError } from "../../api/client";
import { date, dateTime } from "../../format";
import { usePickerFormats, useUserFormat } from "../../session";
import { rowOpener } from "../../rowOpener";
import { dayStart, pickerToday } from "../../picker";

// Moving the organisation from Microsoft 365 or Google Workspace (docs/00 D45): read-only connections, batches of people,
// a report per person. Field names follow BlueDrive's M365 migration so BlueAdmin can show both alike.

type Kind = "M365" | "GOOGLE";
const WORKLOADS = ["MAIL", "CALENDAR", "CONTACTS", "RULES", "SIGNATURES"] as const;

interface Check { signedIn: boolean; signInError: string | null; canReadUsers: boolean | null; canReadMail: boolean | null; canReadCalendar: boolean | null;
  canReadContacts: boolean | null; canReadRules: boolean | null; testedAddress: string | null; detail: string | null }
interface Connection { id: string; kind: Kind; name: string; directoryId: string | null; clientId: string | null; clientEmail: string | null; hasSecret: boolean;
  secretExpiresAt: string | null; createdAt: string; checkedAt: string | null; check: Check | null }
interface Counts { users: number; queued: number; running: number; done: number; failed: number; cancelled: number; notStarted: number }
interface Batch { id: string; name: string; connectionId: string; kind: Kind; workloads: string[]; status: string; counts: Counts; runs: number; lastRunAt: string | null; createdAt: string; mailSince: string | null }
interface WorkloadCounts { imported: number; updated: number; skipped: number; failed: number; error: string | null }
interface Report { workloads: Record<string, WorkloadCounts>; unmapped: { workload: string; item: string; reason: string }[]; unmappedTotal: number }
interface Person { sourceAddress: string; userId: string; targetEmail: string | null; jobId: string | null; status: string; total: number; imported: number; skipped: number;
  failed: number; error: string | null; current: string | null; report: Report; startedAt: string | null; finishedAt: string | null }
interface BatchDetail { batch: Batch; users: Person[] }

const cloudApi = {
  connections: () => api.get<Connection[]>("/api/v1/admin/migration/connections"),
  create: (c: Record<string, unknown>) => api.post<Connection>("/api/v1/admin/migration/connections", c),
  save: (id: string, c: Record<string, unknown>) => api.put<Connection>(`/api/v1/admin/migration/connections/${id}`, c),
  check: (id: string, testAddress: string | null) => api.post<Connection>(`/api/v1/admin/migration/connections/${id}/check`, { testAddress }),
  forgetSecret: (id: string) => api.delete<Connection>(`/api/v1/admin/migration/connections/${id}/secret`),
  remove: (id: string) => api.delete<boolean>(`/api/v1/admin/migration/connections/${id}`),
  batches: () => api.get<Batch[]>("/api/v1/admin/migration/batches"),
  batch: (id: string) => api.get<BatchDetail>(`/api/v1/admin/migration/batches/${id}`),
  createBatch: (b: { connectionId: string; name: string; workloads: string[]; users: { source: string; target: string }[]; mailSince?: string }) =>
    api.post<BatchDetail>("/api/v1/admin/migration/batches", b),
  run: (id: string) => api.post<{ started: number; busy: string[] }>(`/api/v1/admin/migration/batches/${id}/run`, {}),
  cancel: (id: string) => api.post<number>(`/api/v1/admin/migration/batches/${id}/cancel`, {}),
  removeBatch: (id: string) => api.delete<boolean>(`/api/v1/admin/migration/batches/${id}`),
  errors: (id: string, jobId: string) => api.blob(`/api/v1/admin/migration/batches/${id}/jobs/${jobId}/errors.csv`),
};

/** Why something was not carried over; conditions, actions and folders name the source's own term. */
export function reason(t: TFunction, code: string) {
  const exact = t(`cloudMigration.reasons.${code}`, { defaultValue: "" }); // folder_unknown is a code of its own, not a folder name
  if (exact) return exact;
  for (const prefix of ["condition_", "action_", "folder_", "criteria_"]) {
    if (code.startsWith(prefix)) return t(`cloudMigration.reasons.${prefix.slice(0, -1)}`, { name: code.slice(prefix.length) });
  }
  return t(`cloudMigration.reasons.${code}`, { defaultValue: t("cloudMigration.reasons.other", { code }) });
}

const busy = (s: string) => s === "RUNNING" || s === "QUEUED";
const statusColor = (s: string) => (s === "DONE" ? "green" : s === "FAILED" ? "red" : s === "PARTIAL" ? "orange" : busy(s) ? "blue" : "default");

/** "source,target" per line (a CSV export with a header works too): who moves into which BlueMail mailbox. */
export function parsePeople(text: string): { source: string; target: string }[] {
  return text.split(/\r?\n/).map((l) => l.split(/[,;\t]/).map((x) => x.trim().replace(/^"|"$/g, "")))
    .flatMap(([source, target]) => (source?.includes("@") && target?.includes("@") ? [{ source, target }] : []));
}

/** The lines that name nobody to move: they were left out without a word (BUG-654). A first line without any address is a CSV's header. */
export function unreadLines(text: string): string[] {
  return text.split(/\r?\n/).map((l) => l.trim())
    .filter((l, i) => l.replace(/[,;\t"\s]/g, "") !== "" && !(i === 0 && !l.includes("@")) && parsePeople(l).length === 0);
}

function useFail() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  return (e: unknown) => {
    if (e instanceof ApiError && e.fieldErrors.length > 0) {
      void message.error(e.fieldErrors.map((f) => `${f.field}: ${f.message}`).join(" · "));
    } else {
      void message.error(e instanceof ApiError ? e.title : t("errors.generic"));
    }
  };
}

export function CloudMigration() {
  const { t } = useTranslation();
  return (
    <Space direction="vertical" className="bm-full">
      <Typography.Paragraph type="secondary">{t("cloudMigration.intro")}</Typography.Paragraph>
      <Connections />
      <Batches />
    </Space>
  );
}

function Connections() {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const qc = useQueryClient();
  const fail = useFail();
  const list = useQuery({ queryKey: ["cloud-connections"], queryFn: cloudApi.connections });
  const [editing, setEditing] = useState<Connection | "new" | null>(null);
  const [checking, setChecking] = useState<Connection | null>(null);
  const refresh = () => qc.invalidateQueries({ queryKey: ["cloud-connections"] });
  const can = (v: boolean | null | undefined, label: string) =>
    v == null ? null : <Tag key={label} icon={v ? <CheckCircleOutlined /> : <CloseCircleOutlined />} color={v ? "green" : "red"}>{label}</Tag>;
  return (
    <>
      <Space className="bm-full bm-row-between">
        <Typography.Title level={5}>{t("cloudMigration.connections")}</Typography.Title>
        <Button icon={<PlusOutlined />} onClick={() => setEditing("new")}>{t("cloudMigration.addConnection")}</Button>
      </Space>
      <Table<Connection> rowKey="id" size="small" loading={list.isPending} dataSource={list.data ?? []} pagination={false} scroll={{ x: 960 }}
        locale={{ emptyText: t("cloudMigration.noConnections") }}
        columns={[
          { title: t("cloudMigration.name"), render: (_, c) => <Space direction="vertical" size={0}><Typography.Text strong>{c.name}</Typography.Text>
            <Tag>{t(`cloudMigration.kind.${c.kind}`)}</Tag></Space> },
          { title: t("cloudMigration.app"), render: (_, c) => <Typography.Text type="secondary">{c.kind === "M365" ? c.clientId : c.clientEmail}</Typography.Text> },
          { title: t("cloudMigration.secret"), render: (_, c) => c.hasSecret
            ? <Space direction="vertical" size={0}><Tag color="green">{t("cloudMigration.secretKept")}</Tag>
              {c.secretExpiresAt && <Typography.Text type="secondary">{t("cloudMigration.expires", { at: date(c.secretExpiresAt, { ...fmt, timeZone: "UTC" }) })}</Typography.Text>}</Space>
            : <Tag color="red">{t("cloudMigration.noSecret")}</Tag> },
          { title: t("cloudMigration.check"), render: (_, c) => !c.check ? <Typography.Text type="secondary">{t("cloudMigration.notChecked")}</Typography.Text> : (
            <Space wrap size={4}>
              {c.check.signedIn ? <Tag color="green">{t("cloudMigration.signedIn")}</Tag> : <Tag color="red">{t(`cloudMigration.err.${c.check.signInError ?? "migration_connection_failed"}`)}</Tag>}
              {can(c.check.canReadUsers, t("cloudMigration.can.users"))}{can(c.check.canReadMail, t("cloudMigration.can.mail"))}
              {can(c.check.canReadCalendar, t("cloudMigration.can.calendar"))}{can(c.check.canReadContacts, t("cloudMigration.can.contacts"))}
              {can(c.check.canReadRules, t("cloudMigration.can.rules"))}
              {c.check.detail && <Tag color="orange">{t(`cloudMigration.err.${c.check.detail}`)}</Tag>}
            </Space>) },
          { title: <span className="bm-visually-hidden">{t("common.actions")}</span>, render: (_, c) => (
            <Space wrap>
              <Button size="small" onClick={() => setChecking(c)} disabled={!c.hasSecret}>{t("cloudMigration.checkButton")}</Button>
              <Button size="small" onClick={() => setEditing(c)}>{t("cloudMigration.edit")}</Button>
              {c.hasSecret && <Popconfirm title={t("cloudMigration.forgetConfirm")} onConfirm={() => cloudApi.forgetSecret(c.id).then(refresh, fail)}>
                <Button size="small">{t("cloudMigration.forget")}</Button></Popconfirm>}
              <Popconfirm title={t("cloudMigration.deleteConfirm")} onConfirm={() => cloudApi.remove(c.id).then(refresh, fail)}>
                <Button size="small" danger>{t("admin.delete")}</Button></Popconfirm>
            </Space>) },
        ]} />
      {editing && <ConnectionModal connection={editing === "new" ? null : editing} onClose={() => { setEditing(null); void refresh(); }} />}
      {checking && <CheckModal connection={checking} onClose={() => { setChecking(null); void refresh(); }} />}
    </>
  );
}

function ConnectionModal({ connection, onClose }: { connection: Connection | null; onClose: () => void }) {
  const { t } = useTranslation();
  const fail = useFail();
  const [kind, setKind] = useState<Kind>(connection?.kind ?? "M365");
  const [name, setName] = useState(connection?.name ?? "");
  const [directoryId, setDirectoryId] = useState(connection?.directoryId ?? "");
  const [clientId, setClientId] = useState(connection?.clientId ?? "");
  const [secret, setSecret] = useState("");
  const dates = usePickerFormats();
  const [expires, setExpires] = useState(connection?.secretExpiresAt?.slice(0, 10) ?? "");
  const [key, setKey] = useState<{ name: string; text: string } | null>(null);
  const [saving, setSaving] = useState(false);
  const save = async () => {
    setSaving(true);
    try {
      const body = kind === "M365"
        ? { kind, name, directoryId, clientId, secret: secret || null, secretExpiresAt: expires ? `${expires}T00:00:00Z` : null }
        : { kind, name, serviceAccountKey: key?.text ?? null };
      await (connection ? cloudApi.save(connection.id, body) : cloudApi.create(body));
      onClose();
    } catch (e) {
      fail(e);
    } finally {
      setSaving(false);
    }
  };
  return (
    <Modal open title={connection ? t("cloudMigration.editConnection") : t("cloudMigration.addConnection")} onCancel={onClose} onOk={() => void save()}
      okText={t("admin.save")} confirmLoading={saving}>
      <Form layout="vertical">
        {!connection && (
          <Form.Item label={t("cloudMigration.source")}>
            <Radio.Group value={kind} onChange={(e) => setKind(e.target.value as Kind)} optionType="button"
              options={[{ value: "M365", label: t("cloudMigration.kind.M365") }, { value: "GOOGLE", label: t("cloudMigration.kind.GOOGLE") }]} />
          </Form.Item>
        )}
        <Typography.Paragraph type="secondary">{t(kind === "M365" ? "cloudMigration.m365Hint" : "cloudMigration.googleHint")}</Typography.Paragraph>
        <Form.Item label={t("cloudMigration.name")} required htmlFor="cm-conn-name"><Input id="cm-conn-name" value={name} onChange={(e) => setName(e.target.value)} maxLength={200} /></Form.Item>
        {kind === "M365" ? (
          <>
            <Form.Item label={t("cloudMigration.directoryId")} required htmlFor="cm-directory">
              <Input id="cm-directory" autoComplete="off" value={directoryId} onChange={(e) => setDirectoryId(e.target.value)} placeholder="00000000-0000-0000-0000-000000000000" />
            </Form.Item>
            <Form.Item label={t("cloudMigration.clientId")} required htmlFor="cm-client">
              <Input id="cm-client" autoComplete="off" value={clientId} onChange={(e) => setClientId(e.target.value)} placeholder="00000000-0000-0000-0000-000000000000" />
            </Form.Item>
            <Form.Item label={t("cloudMigration.clientSecret")} required={!connection} extra={connection?.hasSecret ? t("cloudMigration.keepSecret") : undefined} htmlFor="cm-secret">
              <Input.Password id="cm-secret" autoComplete="new-password" value={secret} onChange={(e) => setSecret(e.target.value)} />
            </Form.Item>
            <Form.Item label={t("cloudMigration.secretExpires")} htmlFor="cm-expires">
              <DatePicker id="cm-expires" format={dates.date} value={expires ? dayjs(expires) : null} onChange={(d) => setExpires(d?.format("YYYY-MM-DD") ?? "")} />
            </Form.Item>
          </>
        ) : (
          <Form.Item label={t("cloudMigration.serviceAccountKey")} required={!connection} extra={connection?.hasSecret ? t("cloudMigration.keepKey") : undefined}>
            <Upload accept=".json,application/json" showUploadList={false} beforeUpload={(file) => {
              void file.text().then((text) => setKey({ name: file.name, text }));
              return false;
            }}>
              <Button icon={<UploadOutlined />}>{key ? key.name : t("cloudMigration.chooseKey")}</Button>
            </Upload>
          </Form.Item>
        )}
      </Form>
    </Modal>
  );
}

function CheckModal({ connection, onClose }: { connection: Connection; onClose: () => void }) {
  const { t } = useTranslation();
  const fail = useFail();
  const [address, setAddress] = useState(connection.check?.testedAddress ?? "");
  const [working, setWorking] = useState(false);
  return (
    <Modal open title={t("cloudMigration.checkTitle", { name: connection.name })} onCancel={onClose} okText={t("cloudMigration.checkButton")} confirmLoading={working}
      onOk={() => {
        setWorking(true);
        void cloudApi.check(connection.id, address.trim() || null).then(onClose, fail).finally(() => setWorking(false));
      }}>
      <Typography.Paragraph type="secondary">{t("cloudMigration.checkHint")}</Typography.Paragraph>
      <Form layout="vertical">
        <Form.Item label={t("cloudMigration.testAddress")} htmlFor="cm-test-address"><Input id="cm-test-address" type="email" value={address} onChange={(e) => setAddress(e.target.value)} /></Form.Item>
      </Form>
    </Modal>
  );
}

function Batches() {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const qc = useQueryClient();
  const fail = useFail();
  const { message } = App.useApp();
  const list = useQuery({ queryKey: ["cloud-batches"], queryFn: cloudApi.batches,
    refetchInterval: (q) => ((q.state.data ?? []).some((b) => busy(b.status)) ? 4000 : false) });
  const [creating, setCreating] = useState(false);
  const [open, setOpen] = useState<string | null>(null);
  // The details too: opened soon after "Run again" they showed the end of the run before, and never moved on.
  const refresh = () => Promise.all([qc.invalidateQueries({ queryKey: ["cloud-batches"] }), qc.invalidateQueries({ queryKey: ["cloud-batch"] })]);
  return (
    <>
      <Space className="bm-full bm-row-between">
        <Typography.Title level={5}>{t("cloudMigration.batches")}</Typography.Title>
        <Button type="primary" icon={<PlusOutlined />} onClick={() => setCreating(true)}>{t("cloudMigration.newBatch")}</Button>
      </Space>
      <Table<Batch> rowKey="id" size="small" loading={list.isPending} dataSource={list.data ?? []} pagination={{ pageSize: 20, hideOnSinglePage: true }} scroll={{ x: 720 }}
        locale={{ emptyText: t("cloudMigration.noBatches") }} onRow={(b) => rowOpener(() => setOpen(b.id))}
        columns={[
          { title: t("cloudMigration.name"), render: (_, b) => <Space direction="vertical" size={0}><Typography.Text strong>{b.name}</Typography.Text>
            <Typography.Text type="secondary">{b.workloads.map((w) => t(`cloudMigration.workload.${w}`)).join(", ")}</Typography.Text></Space> },
          { title: t("admin.trace.status"), render: (_, b) => <Tag color={statusColor(b.status)}>{t(`cloudMigration.status.${b.status}`)}</Tag> },
          { title: t("cloudMigration.people"), render: (_, b) => t("cloudMigration.peopleValue", { done: b.counts.done, failed: b.counts.failed, users: b.counts.users }) },
          { title: t("cloudMigration.lastRun"), render: (_, b) => (b.lastRunAt ? dateTime(b.lastRunAt, fmt) : "—") },
          { title: <span className="bm-visually-hidden">{t("common.actions")}</span>, render: (_, b) => (
            <Space onClick={(e) => e.stopPropagation()}>
              {busy(b.status)
                ? <Button size="small" onClick={() => void cloudApi.cancel(b.id).then(refresh, fail)}>{t("common.cancel")}</Button>
                : <Button size="small" icon={<ReloadOutlined />} onClick={() => void cloudApi.run(b.id).then((r) => {
                  void message.success(t("cloudMigration.runStarted", { count: r.started }));
                  if (r.busy.length > 0) void message.warning(t("cloudMigration.busy", { list: r.busy.join(", ") }));
                  void refresh();
                }, fail)}>{t("cloudMigration.runAgain")}</Button>}
              {!busy(b.status) && <Popconfirm title={t("cloudMigration.deleteBatchConfirm")} onConfirm={() => cloudApi.removeBatch(b.id).then(refresh, fail)}>
                <Button size="small" danger>{t("admin.delete")}</Button></Popconfirm>}
            </Space>) },
        ]} />
      {creating && <BatchModal onClose={(id) => { setCreating(false); void refresh(); if (id) setOpen(id); }} />}
      {open && <BatchDrawer id={open} onClose={() => { setOpen(null); void refresh(); }} />}
    </>
  );
}

function BatchModal({ onClose }: { onClose: (id?: string) => void }) {
  const { t } = useTranslation();
  const { timeZone } = useUserFormat();
  const dates = usePickerFormats();
  const fail = useFail();
  const connections = useQuery({ queryKey: ["cloud-connections"], queryFn: cloudApi.connections });
  const [connectionId, setConnectionId] = useState<string | undefined>();
  const [name, setName] = useState("");
  const [workloads, setWorkloads] = useState<string[]>([...WORKLOADS]);
  const [people, setPeople] = useState("");
  const [since, setSince] = useState("");
  const [saving, setSaving] = useState(false);
  const parsed = parsePeople(people);
  const unread = unreadLines(people);
  const today = pickerToday(timeZone);
  return (
    <Modal open width={640} title={t("cloudMigration.newBatch")} onCancel={() => onClose()} okText={t("cloudMigration.start")} confirmLoading={saving}
      okButtonProps={{ disabled: !connectionId || !name.trim() || workloads.length === 0 || parsed.length === 0 }}
      onOk={() => {
        setSaving(true);
        // The day starts at midnight in the zone the page shows dates in, not the computer's.
        const mailSince = since ? dayStart(dayjs(since), timeZone) : undefined;
        void cloudApi.createBatch({ connectionId: connectionId!, name, workloads, users: parsed, mailSince }).then((d) => onClose(d.batch.id), fail).finally(() => setSaving(false));
      }}>
      <Form layout="vertical">
        <Form.Item label={t("cloudMigration.connection")} required>
          <Select value={connectionId} onChange={setConnectionId} aria-label={t("cloudMigration.connection")}
            options={(connections.data ?? []).filter((c) => c.hasSecret).map((c) => ({ value: c.id, label: `${c.name} (${t(`cloudMigration.kind.${c.kind}`)})` }))} />
        </Form.Item>
        <Form.Item label={t("cloudMigration.name")} required htmlFor="cm-batch-name"><Input id="cm-batch-name" value={name} onChange={(e) => setName(e.target.value)} maxLength={200} /></Form.Item>
        <Form.Item label={t("cloudMigration.what")} required>
          <Checkbox.Group value={workloads} onChange={(v) => setWorkloads(v as string[])}
            options={WORKLOADS.map((w) => ({ value: w, label: t(`cloudMigration.workload.${w}`) }))} />
        </Form.Item>
        {workloads.includes("MAIL") && (
          <Form.Item label={t("cloudMigration.mailSince")} extra={t("cloudMigration.mailSinceHint")} htmlFor="cm-mail-since">
            <DatePicker id="cm-mail-since" format={dates.date} value={since ? dayjs(since) : null} disabledDate={(d) => d.isAfter(today, "day")} onChange={(d) => setSince(d?.format("YYYY-MM-DD") ?? "")} />
          </Form.Item>
        )}
        <Form.Item label={t("cloudMigration.peopleList")} required extra={t("cloudMigration.peopleHint", { count: parsed.length })} htmlFor="cm-people">
          <Input.TextArea id="cm-people" rows={6} value={people} onChange={(e) => setPeople(e.target.value)} placeholder={"anna@contoso.com,anna@company.vn"} spellCheck={false} />
        </Form.Item>
        {unread.length > 0 && (
          <Alert className="bm-mb" type="warning" showIcon message={t("cloudMigration.unreadLines", { count: unread.length })}
            description={unread.slice(0, 5).map((l) => l.slice(0, 120)).join(" · ") + (unread.length > 5 ? " …" : "")} />
        )}
        <Upload accept=".csv,text/csv" showUploadList={false} beforeUpload={(file) => {
          void file.text().then(setPeople);
          return false;
        }}>
          <Button icon={<UploadOutlined />}>{t("cloudMigration.peopleCsv")}</Button>
        </Upload>
      </Form>
    </Modal>
  );
}

function BatchDrawer({ id, onClose }: { id: string; onClose: () => void }) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const fail = useFail();
  const detail = useQuery({ queryKey: ["cloud-batch", id], queryFn: () => cloudApi.batch(id),
    refetchInterval: (q) => (q.state.data && busy(q.state.data.batch.status) ? 4000 : false) });
  const download = async (p: Person) => {
    const blob = await cloudApi.errors(id, p.jobId!);
    const a = document.createElement("a");
    a.href = URL.createObjectURL(blob);
    a.download = `migration-${p.sourceAddress}.csv`;
    a.click();
    URL.revokeObjectURL(a.href);
  };
  const b = detail.data?.batch;
  const unmapped = (detail.data?.users ?? []).flatMap((p) => p.report.unmapped.map((u) => ({ ...u, person: p.sourceAddress })));
  return (
    <Drawer open width={Math.min(960, window.innerWidth)} title={b?.name ?? t("cloudMigration.batches")} onClose={onClose}>
      {b && (
        <Descriptions size="small" column={{ xs: 1, sm: 2 }} className="bm-mb">
          <Descriptions.Item label={t("admin.trace.status")}><Tag color={statusColor(b.status)}>{t(`cloudMigration.status.${b.status}`)}</Tag></Descriptions.Item>
          <Descriptions.Item label={t("cloudMigration.runs")}>{b.runs}</Descriptions.Item>
          <Descriptions.Item label={t("cloudMigration.what")}>{b.workloads.map((w) => t(`cloudMigration.workload.${w}`)).join(", ")}</Descriptions.Item>
          <Descriptions.Item label={t("cloudMigration.lastRun")}>{b.lastRunAt ? dateTime(b.lastRunAt, fmt) : "—"}</Descriptions.Item>
          {b.workloads.includes("MAIL") && (
            <Descriptions.Item label={t("cloudMigration.mailSince")}>{b.mailSince ? date(b.mailSince, fmt) : t("cloudMigration.allMail")}</Descriptions.Item>
          )}
        </Descriptions>
      )}
      <Table<Person> rowKey="sourceAddress" size="small" loading={detail.isPending} dataSource={detail.data?.users ?? []} pagination={{ pageSize: 50, hideOnSinglePage: true }}
        scroll={{ x: true }}
        columns={[
          { title: t("cloudMigration.person"), render: (_, p) => <Space direction="vertical" size={0}><Typography.Text>{p.sourceAddress}</Typography.Text>
            <Typography.Text type="secondary">→ {p.targetEmail}</Typography.Text></Space> },
          { title: t("admin.trace.status"), render: (_, p) => <Space direction="vertical" size={0}>
            <Tag color={statusColor(p.status)}>{t(`cloudMigration.status.${p.status}`)}</Tag>
            {p.current && busy(p.status) && <Typography.Text type="secondary">{p.current}</Typography.Text>}
            {p.error && <Typography.Text type="danger">{t(`importErrors.${p.error}`, { defaultValue: t(`cloudMigration.err.${p.error}`, { defaultValue: p.error }) })}</Typography.Text>}
          </Space> },
          { title: t("cloudMigration.workload.MAIL"), render: (_, p) => t("import.countsValue", { imported: p.imported, skipped: p.skipped, failed: p.failed }) },
          { title: t("cloudMigration.other"), render: (_, p) => <Space direction="vertical" size={0}>
            {Object.entries(p.report.workloads).filter(([w]) => w !== "MAIL").map(([w, c]) => (
              <Typography.Text key={w} type={c.error ? "warning" : undefined}>
                {t(`cloudMigration.workload.${w}`)}: {c.error ? t(`cloudMigration.err.${c.error}`)
                  : t("cloudMigration.countsValue", { imported: c.imported, updated: c.updated, skipped: c.skipped, failed: c.failed })}
              </Typography.Text>))}
          </Space> },
          { title: <span className="bm-visually-hidden">{t("common.actions")}</span>, render: (_, p) => p.jobId && p.failed > 0
            ? <Button size="small" icon={<DownloadOutlined />} onClick={() => void download(p).catch(fail)}>{t("import.errorsCsv")}</Button> : null },
        ]} />
      {unmapped.length > 0 && (
        <>
          <Typography.Title level={5}>{t("cloudMigration.unmapped")}</Typography.Title>
          <Alert type="info" showIcon className="bm-mb" message={t("cloudMigration.unmappedHint")} />
          <Table rowKey={(u) => `${u.person}-${u.workload}-${u.item}-${u.reason}`} size="small" dataSource={unmapped} pagination={{ pageSize: 20, hideOnSinglePage: true }}
            scroll={{ x: true }}
            columns={[
              { title: t("cloudMigration.person"), dataIndex: "person" },
              { title: t("cloudMigration.what"), render: (_, u) => t(`cloudMigration.workload.${u.workload}`) },
              { title: t("cloudMigration.item"), dataIndex: "item" },
              { title: t("cloudMigration.reason"), render: (_, u) => reason(t, u.reason) },
            ]} />
        </>
      )}
    </Drawer>
  );
}
