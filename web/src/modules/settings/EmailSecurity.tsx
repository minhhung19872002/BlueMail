import { useState } from "react";
import { Alert, App, Button, Form, Input, Popconfirm, Space, Switch, Table, Tag, Typography, Upload } from "antd";
import { SafetyCertificateOutlined, UploadOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { api, ApiError } from "../../api/client";
import { date } from "../../format";
import { useUserFormat } from "../../session";
import { useSaveSettings, useSettings } from "./settingsApi";

// Outlook Trust Center "Email Security" (S/MIME, docs/00 D44): the person's digital IDs, "always sign/encrypt", and the
// certificates collected from other people's signed mail.

export interface SmimeIdentity {
  id: string; subject: string; issuer: string; addresses: string[]; notBefore: string; notAfter: string; thumbprint: string; isDefault: boolean;
}
export interface SmimeCertificate { id: string; address: string; subject: string; issuer: string; notAfter: string; thumbprint: string; seenAt: string }
export interface SmimeState { enabled: boolean; identities: SmimeIdentity[]; certificates: SmimeCertificate[] }

export const smimeKey = ["smime"] as const;

export const smimeApi = {
  get: () => api.get<SmimeState>("/api/v1/smime"),
  import: (file: File, password: string) => {
    const f = new FormData();
    f.append("file", file);
    f.append("password", password);
    return api.form<SmimeIdentity>("/api/v1/smime/identities", f);
  },
  setDefault: (id: string) => api.post<boolean>(`/api/v1/smime/identities/${id}/default`, {}),
  remove: (id: string) => api.delete<boolean>(`/api/v1/smime/identities/${id}`),
  removeCertificate: (id: string) => api.delete<boolean>(`/api/v1/smime/certificates/${id}`),
  recipients: (addresses: string[]) => api.post<{ address: string; canEncrypt: boolean }[]>("/api/v1/smime/recipients", { addresses }),
};

/** The common name of a subject ("CN=An Nguyen, O=…" → "An Nguyen"); a name with a comma is written in quotes, its own quotes doubled (BUG-766). */
export const commonName = (subject: string) => {
  const m = /(?:^|,\s*)CN=(?:"((?:[^"]|"")*)"|([^,]+))/.exec(subject);
  return m?.[1]?.replace(/""/g, '"') ?? m?.[2] ?? subject;
};

export function EmailSecurity() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const fmt = useUserFormat();
  const qc = useQueryClient();
  const s = useSettings();
  const saveSettings = useSaveSettings();
  const q = useQuery({ queryKey: smimeKey, queryFn: smimeApi.get });
  const [file, setFile] = useState<File | null>(null);
  const [password, setPassword] = useState("");
  const [busy, setBusy] = useState(false);
  const refresh = () => qc.invalidateQueries({ queryKey: smimeKey });
  const fail = (e: unknown) => void message.error(e instanceof ApiError ? e.title : t("errors.generic"));
  const run = async (fn: () => Promise<unknown>, done?: string) => {
    setBusy(true);
    try {
      await fn();
      if (done) void message.success(done);
      await refresh();
    } catch (e) {
      fail(e);
    } finally {
      setBusy(false);
    }
  };
  const save = (patch: { smimeSignAll?: boolean; smimeEncryptAll?: boolean }) =>
    void saveSettings(patch).then(() => void message.success(t("settings.saved")), fail);

  if (!q.data || !s) return null;
  const state = q.data;
  const hasId = state.identities.length > 0;
  return (
    <Space direction="vertical" size="large" className="bm-full" data-testid="email-security">
      <Typography.Paragraph type="secondary">{t("smime.intro")}</Typography.Paragraph>
      {!state.enabled && <Alert type="warning" showIcon message={t("smime.disabled")} />}

      <Form layout="vertical" disabled={!state.enabled}>
        <Form.Item label={t("smime.signAll")} extra={!hasId ? t("smime.needId") : undefined}>
          <Switch checked={s.smimeSignAll} disabled={!hasId && !s.smimeSignAll} onChange={(smimeSignAll) => save({ smimeSignAll })} aria-label={t("smime.signAll")} />
        </Form.Item>
        <Form.Item label={t("smime.encryptAll")} extra={t("smime.encryptAllHelp")}>
          <Switch checked={s.smimeEncryptAll} disabled={!hasId && !s.smimeEncryptAll} onChange={(smimeEncryptAll) => save({ smimeEncryptAll })}
            aria-label={t("smime.encryptAll")} />
        </Form.Item>
      </Form>

      <div>
        <Typography.Title level={5}>{t("smime.ids")}</Typography.Title>
        <Table<SmimeIdentity> rowKey="id" size="small" pagination={false} dataSource={state.identities} scroll={{ x: true }}
          locale={{ emptyText: t("smime.noIds") }}
          columns={[
            {
              title: t("smime.certificate"),
              render: (_, x) => (
                <Space direction="vertical" size={0}>
                  <span><SafetyCertificateOutlined /> {commonName(x.subject)} {x.isDefault && <Tag color="blue">{t("smime.default")}</Tag>}</span>
                  <Typography.Text type="secondary">{x.addresses.join(", ")}</Typography.Text>
                </Space>
              ),
            },
            { title: t("smime.issuer"), render: (_, x) => commonName(x.issuer) },
            { title: t("smime.validUntil"), render: (_, x) => date(x.notAfter, fmt) },
            {
              title: "",
              render: (_, x) => (
                <Space wrap>
                  {!x.isDefault && <Button size="small" onClick={() => void run(() => smimeApi.setDefault(x.id))}>{t("smime.makeDefault")}</Button>}
                  <Popconfirm title={t("smime.removeConfirm")} description={t("smime.removeWarning")} onConfirm={() => run(() => smimeApi.remove(x.id))}>
                    <Button size="small" danger>{t("smime.remove")}</Button>
                  </Popconfirm>
                </Space>
              ),
            },
          ]} />
      </div>

      {state.enabled && (
        <div>
          <Typography.Title level={5}>{t("smime.import")}</Typography.Title>
          <Typography.Paragraph type="secondary">{t("smime.importHelp")}</Typography.Paragraph>
          <Space wrap align="start">
            <Upload accept=".pfx,.p12" maxCount={1} beforeUpload={(f) => { setFile(f); return false; }} onRemove={() => setFile(null)}
              fileList={file ? [{ uid: "pfx", name: file.name, status: "done" }] : []}>
              <Button icon={<UploadOutlined />}>{t("smime.chooseFile")}</Button>
            </Upload>
            <Input.Password placeholder={t("smime.password")} aria-label={t("smime.password")} value={password} onChange={(e) => setPassword(e.target.value)}
              autoComplete="off" className="bm-smime-password" />
            <Button type="primary" loading={busy} disabled={!file}
              onClick={() => void run(async () => {
                await smimeApi.import(file!, password);
                setFile(null);
                setPassword("");
              }, t("smime.imported"))}>
              {t("smime.importButton")}
            </Button>
          </Space>
        </div>
      )}

      <div>
        <Typography.Title level={5}>{t("smime.others")}</Typography.Title>
        <Typography.Paragraph type="secondary">{t("smime.othersHelp")}</Typography.Paragraph>
        <Table<SmimeCertificate> rowKey="id" size="small" pagination={{ pageSize: 10, hideOnSinglePage: true }} dataSource={state.certificates} scroll={{ x: true }}
          locale={{ emptyText: t("smime.noOthers") }}
          columns={[
            { title: t("smime.address"), dataIndex: "address" },
            { title: t("smime.issuer"), render: (_, x) => commonName(x.issuer) },
            { title: t("smime.validUntil"), render: (_, x) => date(x.notAfter, fmt) },
            {
              title: "",
              render: (_, x) => (
                <Popconfirm title={t("smime.removeOtherConfirm")} onConfirm={() => run(() => smimeApi.removeCertificate(x.id))}>
                  <Button size="small">{t("smime.remove")}</Button>
                </Popconfirm>
              ),
            },
          ]} />
      </div>
    </Space>
  );
}
