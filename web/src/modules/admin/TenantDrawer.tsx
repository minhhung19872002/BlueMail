import { App, Button, Checkbox, Descriptions, Drawer, Form, Input, InputNumber, Select, Space, Typography } from "antd";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { ApiError } from "../../api/client";
import { bytes, decimalSeparator } from "../../format";
import { adminApi, type TenantDetail } from "./adminApi";
import { accentPattern, parseBranding, withBranding } from "../../layout/branding";
import { matchesTimeZone, timeZoneOptions } from "../../timeZones";

type TenantForm = Omit<TenantDetail, "id" | "code" | "status" | "usage"> & { logoUrl?: string; accentColor?: string };

/** A customer organisation for the platform administrator (PROMPT 7.6): limits, usage, suspension mode (support sessions are BlueID's, docs/13). */
export function TenantDrawer({ id, canEdit, onClose }: { id: string; canEdit: boolean; onClose: () => void }) {
  const { t, i18n } = useTranslation();
  const { message } = App.useApp();
  const tenant = useQuery({ queryKey: ["admin-tenant", id], queryFn: () => adminApi.tenant(id) });
  const fail = (e: unknown) => void message.error(e instanceof ApiError ? (e.fieldErrors[0]?.message ?? e.title) : t("errors.generic"));
  const d = tenant.data;

  return (
    <Drawer open width="min(720px, 100vw)" title={d?.name} onClose={onClose}>
      {d && (
        <Space direction="vertical" className="bm-full">
          <Descriptions size="small" column={1} bordered items={[
            { key: "code", label: t("adminTenants.code"), children: d.code },
            { key: "users", label: t("adminTenants.users"), children: `${d.usage.users}${d.userLimit ? ` / ${d.userLimit}` : ""}` },
            { key: "storage", label: t("admin.users.storage"), children: bytes(d.usage.storageBytes, i18n.language) },
            { key: "mail", label: t("admin.tenants.mail30d"), children: t("admin.tenants.mail30dValue", { received: d.usage.received30d, sent: d.usage.sent30d }) },
            { key: "domains", label: t("adminTenants.domains"), children: d.usage.domains.join(", ") },
          ]} />
          <Form<TenantForm> layout="vertical" disabled={!canEdit} initialValues={{ ...d, ...parseBranding(d.branding) }} key={JSON.stringify({ ...d, usage: null }) /* not the usage: read again after a lost connection, it took what was being typed */}
            onFinish={({ logoUrl, accentColor, ...v }) => void adminApi.updateTenant(id, { ...v, branding: withBranding(d.branding, logoUrl, accentColor) }).then(() => { void message.success(t("settings.saved")); return tenant.refetch(); }, fail)}>
            <Form.Item name="name" label={t("adminTenants.name")} rules={[{ required: true }]}><Input dir="auto" /></Form.Item>
            <Form.Item name="plan" label={t("admin.tenants.plan")} rules={[{ required: true }]}><Input /></Form.Item>
            <Form.Item name="userLimit" label={t("admin.tenants.userLimit")} rules={[{ required: true }]} extra={t("admin.tenants.zeroUnlimited")}><InputNumber min={0} /></Form.Item>
            <Form.Item name="storageQuotaBytes" label={t("admin.tenants.storageGb")} rules={[{ required: true }]} extra={t("admin.tenants.zeroUnlimited")}
              getValueProps={(v: number | null) => ({ value: v === null ? null : Math.round((v / 1024 ** 3) * 1000) / 1000 })} normalize={(v: number | null) => (v === null ? null : Math.round(v * 1024 ** 3))}><InputNumber min={0} decimalSeparator={decimalSeparator(i18n.language)} /></Form.Item>
            <Form.Item name="outboundDailyLimit" label={t("admin.tenants.dailyLimit")} rules={[{ required: true }]} extra={t("admin.tenants.zeroUnlimited")}><InputNumber min={0} /></Form.Item>
            <Form.Item name="defaultLocale" label={t("admin.tenants.locale")}><Select options={[{ value: "vi", label: "Tiếng Việt" }, { value: "en", label: "English" }]} /></Form.Item>
            <Form.Item name="defaultTimeZone" label={t("admin.tenants.timeZone")}>
              <Select showSearch filterOption={matchesTimeZone} options={timeZoneOptions()} />
            </Form.Item>
            <Form.Item name="logoUrl" label={t("admin.tenants.logoUrl")} extra={t("admin.tenants.logoUrlHint")}
              rules={[{ type: "url", pattern: /^https:\/\//, message: t("admin.tenants.logoUrlInvalid") }]}><Input dir="ltr" inputMode="url" /></Form.Item>
            <Form.Item name="accentColor" label={t("admin.tenants.accentColor")} extra={t("admin.tenants.accentColorHint")}
              rules={[{ pattern: accentPattern, message: t("admin.tenants.accentColorInvalid") }]}><Input dir="ltr" maxLength={7} /></Form.Item>
            <Form.Item name="suspendTemporary" valuePropName="checked" extra={t("admin.tenants.suspendModeHint")}><Checkbox>{t("admin.tenants.suspendMode")}</Checkbox></Form.Item>
            {canEdit && <Button type="primary" htmlType="submit">{t("admin.save")}</Button>}
          </Form>
          {canEdit && (
            <>
              <Typography.Title level={5}>{t("admin.tenants.export")}</Typography.Title>
              <Typography.Text type="secondary">{t("admin.tenants.exportHint")}</Typography.Text>
              <Button onClick={() => void adminApi.exportTenant(id).then(() => void message.success(t("compliance.exportQueued")), fail)}>{t("admin.tenants.export")}</Button>
            </>
          )}
        </Space>
      )}
    </Drawer>
  );
}
