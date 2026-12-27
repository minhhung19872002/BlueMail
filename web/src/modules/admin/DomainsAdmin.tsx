import { useState } from "react";
import { Alert, App, Button, Drawer, Input, List, Radio, Select, Space, Table, Tag, Typography } from "antd";
import { CopyOutlined, DeleteOutlined, PlusOutlined, ReloadOutlined, SyncOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { ApiError } from "../../api/client";
import { dateTime } from "../../format";
import { useCan, useUserFormat } from "../../session";
import { rowOpener } from "../../rowOpener";
import { AdminPermission, adminApi, type DnsRecordCheck, type Domain, type MailRouting } from "./adminApi";

const stateColor: Record<DnsRecordCheck["state"], string> = { OK: "green", MISSING: "red", WRONG: "orange", UNKNOWN: "default" };

/** Domains (PROMPT 7.2): add, publish the records shown, check DNS, aliases, catch-all, DKIM rotation, mail routing (docs/00 D39). */
export function DomainsAdmin() {
  const { t } = useTranslation();
  const { message, modal } = App.useApp();
  const qc = useQueryClient();
  const canEdit = useCan(AdminPermission.DomainsEdit);
  const domains = useQuery({ queryKey: ["admin-domains"], queryFn: adminApi.domains });
  const [name, setName] = useState("");
  const [aliasOf, setAliasOf] = useState<string | null>(null);
  const [open, setOpen] = useState<string | null>(null);
  const fail = (e: unknown) => void message.error(e instanceof ApiError ? e.title : t("errors.generic"));
  const refresh = () => qc.invalidateQueries({ queryKey: ["admin-domains"] });

  const add = async () => {
    try {
      const id = await adminApi.addDomain(name.trim(), aliasOf);
      setName("");
      setAliasOf(null);
      await refresh();
      setOpen(id);
    } catch (e) {
      fail(e);
    }
  };

  const ok = (b: boolean) => <Tag color={b ? "green" : "default"}>{b ? "✓" : "—"}</Tag>;

  return (
    <>
      {canEdit && (
        <Space.Compact className="bm-full bm-settings-gap bm-admin-add">
          <Input value={name} onChange={(e) => setName(e.target.value)} placeholder={t("admin.domains.add")} aria-label={t("admin.domains.add")} onPressEnter={() => void add()} />
          <Select allowClear placeholder={t("admin.domains.aliasOf")} aria-label={t("admin.domains.aliasOf")} value={aliasOf ?? undefined} onChange={(v?: string) => setAliasOf(v ?? null)}
            className="bm-filter-select" options={(domains.data ?? []).filter((d) => !d.aliasOf).map((d) => ({ value: d.id, label: d.domain }))} />
          <Button type="primary" icon={<PlusOutlined />} disabled={!name.trim()} onClick={() => void add()}>{t("admin.add")}</Button>
        </Space.Compact>
      )}
      <Table<Domain> scroll={{ x: "max-content" }} rowKey="id" size="small" pagination={false} dataSource={domains.data ?? []} loading={domains.isPending}
        onRow={(d) => rowOpener(() => setOpen(d.id))}
        columns={[
          { title: t("admin.domains.domain"), render: (_, d) => <Space>{d.domain}{d.isPrimary && <Tag color="blue">{t("admin.domains.primary")}</Tag>}{d.aliasOf && <Tag>{t("admin.domains.aliasTag", { of: d.aliasOf })}</Tag>}{d.mailRouting === "INTERNAL_RELAY" && <Tag color="purple">{t("admin.domains.relayTag")}</Tag>}</Space> },
          { title: t("admin.domains.verified"), render: (_, d) => (d.verified ? <Tag color="green">{t("admin.domains.yes")}</Tag> : <Tag color="red">{t("admin.domains.no")}</Tag>) },
          { title: "MX", render: (_, d) => ok(d.mxOk) },
          { title: "SPF", render: (_, d) => ok(d.spfOk) },
          { title: "DKIM", render: (_, d) => ok(d.dkimOk) },
          { title: "DMARC", render: (_, d) => ok(d.dmarcOk) },
          { title: "MTA-STS", render: (_, d) => ok(d.mtaStsOk) },
        ]} />
      {open && <DomainDrawer id={open} canEdit={canEdit} onClose={() => { setOpen(null); void refresh(); }}
        onDelete={(d) => modal.confirm({ title: t("admin.domains.deleteConfirm", { domain: d.domain }), okButtonProps: { danger: true },
          onOk: async () => { try { await adminApi.deleteDomain(d.id); setOpen(null); await refresh(); } catch (e) { fail(e); } } })} />}
    </>
  );
}

function DomainDrawer({ id, canEdit, onClose, onDelete }: { id: string; canEdit: boolean; onClose: () => void; onDelete: (d: Domain) => void }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const fmt = useUserFormat();
  const qc = useQueryClient();
  const [checking, setChecking] = useState(false);
  const data = useQuery({ queryKey: ["admin-domain", id], queryFn: () => adminApi.records(id, false) });
  // null: not typed in yet; saving then keeps the address there is (BUG-641).
  const [catchAll, setCatchAll] = useState<string | null>(null);
  const fail = (e: unknown) => void message.error(e instanceof ApiError ? e.title : t("errors.generic"));
  const check = async () => {
    setChecking(true);
    try {
      qc.setQueryData(["admin-domain", id], await adminApi.records(id, true));
    } catch (e) {
      fail(e);
    } finally {
      setChecking(false);
    }
  };
  // A browser may refuse the clipboard, and outside https it has none: say so instead of letting an old value be pasted into the DNS.
  const copy = async (v: string) => {
    try {
      await navigator.clipboard.writeText(v);
      void message.success(t("admin.copied"));
    } catch {
      void message.error(t("admin.copyFailed"));
    }
  };
  const d = data.data?.domain;
  // Outside mail goes to another system while BlueMail keeps, or refuses, what is sent from here (BUG-739).
  const mxElsewhere = d?.mailRouting === "AUTHORITATIVE" ? data.data?.records.find((r) => r.kind === "MX" && r.state === "WRONG")?.found ?? [] : [];
  // A shared domain may well keep the other system's MX: nothing is wrong, and nothing has to be changed (BUG-1029).
  const mxShared = (r: DnsRecordCheck) => d?.mailRouting === "INTERNAL_RELAY" && r.kind === "MX" && r.state === "WRONG";
  const saveCatchAll = async () => {
    try {
      await adminApi.catchAll(id, (catchAll ?? d?.catchAllTarget)?.trim() || null);
      await data.refetch(); // opened again soon, the drawer showed the address from before
      setCatchAll(null);
      message.success(t("settings.saved"));
    } catch (e) {
      fail(e);
    }
  };
  const setRouting = async (routing: MailRouting) => {
    try {
      await adminApi.mailRouting(id, routing);
      await data.refetch();
      message.success(t("settings.saved"));
    } catch (e) {
      fail(e);
    }
  };

  return (
    <Drawer open width="min(980px, 100vw)" title={d?.domain} onClose={onClose} extra={canEdit && d && !d.isPrimary &&
      <Button danger icon={<DeleteOutlined />} onClick={() => onDelete(d)}>{t("admin.delete")}</Button>}>
      {d && (
        <Space direction="vertical" className="bm-full">
          {!d.verified && <Alert type="warning" showIcon message={t("admin.domains.unverified")} />}
          {mxElsewhere.length > 0 && <Alert type="warning" showIcon message={t("admin.domains.mxElsewhere", { servers: mxElsewhere.join(", ") })}
            description={t("admin.domains.mxElsewhereHint", { shared: t("admin.domains.routing.INTERNAL_RELAY") })} />}
          <Space wrap>
            <Button type="primary" icon={<ReloadOutlined />} loading={checking} onClick={() => void check()}>{t("admin.domains.check")}</Button>
            {d.lastCheckedAt && <Typography.Text type="secondary">{t("admin.domains.lastChecked", { at: dateTime(d.lastCheckedAt, fmt) })}</Typography.Text>}
          </Space>
          <Table<DnsRecordCheck> rowKey={(r) => r.kind + r.name + r.expected} size="small" pagination={false} dataSource={data.data?.records ?? []} scroll={{ x: true }}
            columns={[
              { title: t("admin.domains.record"), render: (_, r) => <Space direction="vertical" size={0}><strong>{t(`admin.domains.kind.${r.kind}`)}</strong>{!r.required && <Typography.Text type="secondary">{t(r.kind === "VERIFICATION" ? "admin.domains.verifiedDone" : "admin.domains.recommended")}</Typography.Text>}</Space> },
              { title: t("admin.domains.type"), dataIndex: "type" },
              { title: t("admin.domains.name"), render: (_, r) => <Space><code className="bm-query bm-dns-name">{r.name}</code><Button size="small" type="text" icon={<CopyOutlined />} aria-label={t("admin.copy")} onClick={() => copy(r.name)} /></Space> },
              { title: t("admin.domains.value"), render: (_, r) => <Space><code className="bm-query bm-dns-value">{r.expected}</code><Button size="small" type="text" icon={<CopyOutlined />} aria-label={t("admin.copy")} onClick={() => copy(r.expected)} /></Space> },
              { title: t("admin.domains.state"), render: (_, r) => <Space direction="vertical" size={0}>{mxShared(r) ? <Tag>{t("admin.domains.mxShared")}</Tag> : <Tag color={stateColor[r.state]}>{t(`admin.domains.st.${r.state}`)}</Tag>}
                {r.state === "WRONG" && r.found.map((f) => <Typography.Text key={f} type="secondary" className="bm-query">{t("admin.domains.found", { value: f })}</Typography.Text>)}</Space> },
            ]} />
          <Typography.Title level={5}>{t("admin.domains.kind.DKIM")}</Typography.Title>
          <List size="small" dataSource={d.dkimKeys} renderItem={(k) => (
            <List.Item>{k.selector} <Tag>{t(`admin.domains.dkim.${k.status}`)}</Tag>{k.retireAt && t("admin.domains.retireAt", { at: dateTime(k.retireAt, fmt) })}</List.Item>
          )} />
          {canEdit && <Button icon={<SyncOutlined />} onClick={() => void adminApi.rotateDkim(id).then(() => data.refetch(), fail)}>{t("admin.domains.rotate")}</Button>}
          <Typography.Title level={5}>{t("admin.domains.routing.title")}</Typography.Title>
          <Radio.Group value={d.mailRouting} disabled={!canEdit} onChange={(e) => void setRouting(e.target.value as MailRouting)} aria-label={t("admin.domains.routing.title")}>
            <Space direction="vertical">
              <Radio value="AUTHORITATIVE"><strong>{t("admin.domains.routing.AUTHORITATIVE")}</strong><br /><Typography.Text type="secondary">{t("admin.domains.routing.AUTHORITATIVE_hint")}</Typography.Text></Radio>
              <Radio value="INTERNAL_RELAY"><strong>{t("admin.domains.routing.INTERNAL_RELAY")}</strong><br /><Typography.Text type="secondary">{t("admin.domains.routing.INTERNAL_RELAY_hint")}</Typography.Text></Radio>
            </Space>
          </Radio.Group>
          {canEdit && d.mailRouting === "AUTHORITATIVE" && (
            <>
              <Typography.Title level={5}>{t("admin.domains.catchAll")}</Typography.Title>
              <Space.Compact className="bm-full">
                <Input value={catchAll ?? d.catchAllTarget ?? ""} placeholder={t("admin.domains.catchAllHint")} aria-label={t("admin.domains.catchAll")} onChange={(e) => setCatchAll(e.target.value)} />
                <Button onClick={() => void saveCatchAll()}>{t("admin.save")}</Button>
              </Space.Compact>
            </>
          )}
        </Space>
      )}
    </Drawer>
  );
}
