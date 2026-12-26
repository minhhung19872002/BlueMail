import { useState } from "react";
import { Alert, App, Button, Input, Modal, Progress, Space, Typography } from "antd";
import { MailOutlined } from "@ant-design/icons";
import { useTranslation } from "react-i18next";
import { ApiError } from "../../api/client";
import { composeApi, emptyDraft } from "../compose/composeApi";
import { useMailbox } from "../../store/mailbox";
import { contactsApi } from "./contactsApi";
import { mergeSend, type MergeTarget } from "./mergeSend";

export const MaxMerge = 100;

/** Fields of the merge: {{name}} (first word of the name, or the address), {{fullName}}, {{email}}. */
export function mergeText(template: string, c: { displayName: string; email: string }): string {
  const full = c.displayName.trim() || c.email;
  const first = c.displayName.trim().split(/\s+/)[0] || c.email;
  return template.replace(/\{\{\s*(name|fullName|email)\s*\}\}/g, (_, f: string) => (f === "name" ? first : f === "fullName" ? full : c.email));
}

const escapeHtml = (s: string) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");

/** Plain text with line breaks as safe HTML paragraphs (the merged values are text, never markup). */
export function textToHtml(text: string): string {
  return text.split(/\n{2,}/).map((p) => `<p>${escapeHtml(p).replace(/\n/g, "<br>")}</p>`).join("");
}

/** The people of a group who have an address; more than one merge takes means there are others (BUG-645). */
export async function mergeTargets(groupId: string): Promise<MergeTarget[]> {
  const targets: MergeTarget[] = [];
  for (let page = 1; targets.length <= MaxMerge; page++) {
    const r = await contactsApi.list("", groupId, false, page);
    targets.push(...r.items.filter((c) => c.emails.length > 0).map((c) => ({ displayName: c.displayName, email: c.emails[0]!.value })));
    if (r.items.length < r.pageSize) break;
  }
  return targets;
}

/**
 * Outlook "Mail Merge": one message per contact of a group, each with its own fields. Every message is an ordinary
 * draft sent through the usual path (limits, spam checks, signing, undo window), one after the other.
 */
export function MailMerge({ groupId, groupName }: { groupId: string; groupName: string }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const [open, setOpen] = useState(false);
  const [subject, setSubject] = useState("");
  const [body, setBody] = useState("{{fullName}},\n\n");
  const [targets, setTargets] = useState<MergeTarget[] | null>(null);
  const [failed, setFailed] = useState<string | null>(null);
  const [done, setDone] = useState<number | null>(null);
  const [busy, setBusy] = useState(false);

  const load = async () => {
    setOpen(true);
    setDone(null);
    setFailed(null);
    setTargets(null); // never those of the group before: "Send" would write to them
    try {
      setTargets(await mergeTargets(groupId));
    } catch (e) {
      message.error(e instanceof ApiError && e.title ? e.title : t("errors.actionFailed"));
    }
  };

  const send = async () => {
    if (!targets) return;
    setBusy(true);
    setDone(0);
    setFailed(null);
    const now = targets.slice(0, MaxMerge);
    const { left, error } = await mergeSend(now, (c) => ({ ...emptyDraft(), to: [{ name: c.displayName || null, address: c.email }], subject: mergeText(subject, c), html: textToHtml(mergeText(body, c)) }),
      composeApi.in(useMailbox.getState().mailboxId), () => setDone((n) => (n ?? 0) + 1));
    setBusy(false);
    if (left.length < now.length) message.success(t("mailMerge.sent", { count: now.length - left.length }));
    if (left.length === 0) {
      setOpen(false);
      return;
    }
    // The window stays with those who did not get theirs: "Send" tries only them again.
    setTargets(left);
    setDone(null);
    message.error(t("mailMerge.left", { count: left.length })); // seen also when the person went to another page meanwhile
    setFailed(error instanceof ApiError && error.title ? error.title : t("errors.actionFailed"));
  };

  const preview = targets?.[0];
  return (
    <>
      <Button icon={<MailOutlined />} onClick={() => void load()}>{t("mailMerge.button")}</Button>
      {open && (
        <Modal open title={t("mailMerge.title", { group: groupName })} onCancel={() => !busy && setOpen(false)} okText={t("mailMerge.send", { count: Math.min(targets?.length ?? 0, MaxMerge) })}
          okButtonProps={{ loading: busy, disabled: !targets?.length || !subject.trim() || !body.trim() }} onOk={() => void send()} width={640} destroyOnHidden>
          <Typography.Paragraph type="secondary">
            {t("mailMerge.intro")}{" "}
            {(["name", "fullName", "email"] as const).map((f) => (
              <span key={f}><Typography.Text code>{`{{${f}}}`}</Typography.Text> {t(`mailMerge.fields.${f}`)} </span>
            ))}
          </Typography.Paragraph>
          {targets && targets.length > MaxMerge && <Alert type="warning" showIcon message={t("mailMerge.tooMany", { max: MaxMerge })} style={{ marginBlockEnd: 8 }} />}
          <Space direction="vertical" style={{ inlineSize: "100%" }}>
            <Input value={subject} onChange={(e) => setSubject(e.target.value)} placeholder={t("compose.subject")} aria-label={t("compose.subject")} maxLength={500} dir="auto" />
            <Input.TextArea value={body} onChange={(e) => setBody(e.target.value)} rows={8} aria-label={t("mailMerge.body")} dir="auto" />
            {preview && (
              <div className="bm-merge-preview">
                <Typography.Text type="secondary">{t("mailMerge.preview", { email: preview.email })}</Typography.Text>
                <Typography.Paragraph strong>{mergeText(subject, preview)}</Typography.Paragraph>
                <Typography.Paragraph className="bm-pre-wrap">{mergeText(body, preview)}</Typography.Paragraph>
              </div>
            )}
            {failed && targets && (
              <Alert type="error" showIcon message={t("mailMerge.left", { count: targets.length })}
                description={`${failed} ${targets.slice(0, 5).map((c) => c.email).join(", ")}${targets.length > 5 ? "…" : ""}`} />
            )}
            {targets && targets.length === 0 && <Alert type="info" showIcon message={t("mailMerge.empty")} />}
            {done !== null && targets && <Progress percent={Math.round((done / Math.min(targets.length, MaxMerge)) * 100)} aria-label={t("common.progress")} />}
          </Space>
        </Modal>
      )}
    </>
  );
}
