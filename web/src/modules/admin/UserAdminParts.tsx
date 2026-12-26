import { App, Button, Descriptions, Drawer, Form, InputNumber, Space, Switch, Table, Tag, Typography } from "antd";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { ApiError } from "../../api/client";
import { BlueIdPortalNotice } from "../../auth/BlueIdPortalNotice";
import { bytes, dateTime, decimalSeparator } from "../../format";
import { useCan, useUserFormat } from "../../session";
import { AdminPermission, adminApi } from "./adminApi";

const GB = 1024 * 1024 * 1024;

/** A size in GB as people read it: 5,000,000,000 bytes were 4.656612873077393. */
const inGb = (n: number) => Math.round((n / GB) * 1000) / 1000;

/**
 * One person's mail (PROMPT 7.1, docs/13): storage, organisational unit, mail programs, sign-ins. Name, addresses, password,
 * administrator role and deletion are BlueID's and are changed in the BlueID portal.
 */
export function UserDrawer({ id, onClose }: { id: string; onClose: () => void }) {
  const { t, i18n } = useTranslation();
  const { message } = App.useApp();
  const fmt = useUserFormat();
  const qc = useQueryClient();
  const canEdit = useCan(AdminPermission.UsersEdit);
  const user = useQuery({ queryKey: ["admin-user", id], queryFn: () => adminApi.user(id) });
  const units = useQuery({ queryKey: ["admin-org-units"], queryFn: adminApi.orgUnits });
  const fail = (e: unknown) => void message.error(e instanceof ApiError ? (e.fieldErrors[0]?.message ?? e.title) : t("errors.generic"));
  const refresh = () => Promise.all([user.refetch(), qc.invalidateQueries({ queryKey: ["admin-users"] })]);
  const u = user.data;

  return (
    <Drawer open width="min(760px, 100vw)" title={u?.displayName} onClose={onClose}>
      {u && (
        <Space direction="vertical" className="bm-full">
          <Descriptions size="small" column={1} bordered items={[
            { key: "email", label: t("adminUsers.email"), children: u.email },
            { key: "status", label: t("adminUsers.status"), children: <Tag>{t(`userStatus.${u.status}`)}</Tag> },
            { key: "usage", label: t("admin.users.storage"),
              children: u.hasMailbox ? `${bytes(u.usedBytes, i18n.language)} / ${bytes(u.quotaBytes, i18n.language)}` : t("admin.users.noMailbox") },
            { key: "last", label: t("adminUsers.lastLogin"), children: u.lastLoginAt ? dateTime(u.lastLoginAt, fmt) : t("adminUsers.never") },
            { key: "aliases", label: t("admin.users.aliases"), children: u.aliases.length ? u.aliases.join(", ") : "—" },
            { key: "unit", label: t("admin.users.orgUnit"), children: (units.data ?? []).find((o) => o.id === u.orgUnitId)?.name ?? "—" },
          ]} />
          <BlueIdPortalNotice what="people" />
          {u.hasMailbox && <Form layout="vertical" disabled={!canEdit} key={u.id + u.quotaBytes}
            initialValues={{ quotaGb: inGb(u.quotaBytes), imapEnabled: u.imapEnabled }}
            onFinish={(v: { quotaGb: number; imapEnabled: boolean }) =>
              void adminApi.updateUser(id, { displayName: u.displayName, isTenantAdmin: u.isTenantAdmin, quotaBytes: v.quotaGb === inGb(u.quotaBytes) ? u.quotaBytes : Math.round(v.quotaGb * GB),
                orgUnitId: u.orgUnitId, imapEnabled: v.imapEnabled })
                .then(() => { void message.success(t("settings.saved")); return refresh(); }, fail)}>
            <Form.Item name="quotaGb" label={t("admin.users.quotaGb")} rules={[{ required: true }]}><InputNumber min={0.1} step={1} decimalSeparator={decimalSeparator(i18n.language)} /></Form.Item>
            <Form.Item name="imapEnabled" valuePropName="checked" label={t("admin.users.imap")}><Switch /></Form.Item>
            {canEdit && <Button type="primary" htmlType="submit">{t("admin.save")}</Button>}
          </Form>}

          <Typography.Title level={5}>{t("admin.users.signIns")}</Typography.Title>
          <Table rowKey={(r) => r.at + r.protocol} size="small" pagination={false} dataSource={u.recentLogins} scroll={{ x: true }}
            columns={[
              { title: t("admin.trace.at"), render: (_, l) => dateTime(l.at, fmt) },
              { title: t("admin.users.protocol"), dataIndex: "protocol" },
              { title: t("admin.users.result"), render: (_, l) => <Tag color={l.result === "SUCCESS" ? "green" : "red"}>{t(`admin.users.results.${l.result}`, { defaultValue: l.result })}</Tag> },
              { title: "IP", dataIndex: "ip" },
            ]} />
        </Space>
      )}
    </Drawer>
  );
}
