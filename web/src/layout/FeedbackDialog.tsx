import { useEffect, useState } from "react";
import { App, Checkbox, Form, Input, Modal, Radio, Rate, Select, Typography } from "antd";
import { StarFilled } from "@ant-design/icons";
import { useTranslation } from "react-i18next";
import { version } from "../../package.json";
import { api, ApiError } from "../api/client";
import { focusField } from "../dialogFocus";

/** Fired by Help › Send feedback (ribbon) and the account menu; the dialog lives once in the app shell. */
export const feedbackEvent = "bm:feedback";

export const feedbackKinds = ["PROBLEM", "SUGGESTION", "PRAISE"] as const;
export const feedbackAreas = ["mail", "compose", "calendar", "contacts", "tasks", "search", "attachments", "settings", "other"] as const;
export const feedbackMaxText = 4000;

/** The area a page is about, so the form starts on it (the person may change it). */
export function areaOf(pathname: string): (typeof feedbackAreas)[number] {
  if (pathname.startsWith("/calendar")) return "calendar";
  if (pathname.startsWith("/contacts")) return "contacts";
  if (pathname.startsWith("/tasks")) return "tasks";
  if (pathname.startsWith("/settings")) return "settings";
  if (pathname.startsWith("/mail")) return "mail";
  return "other";
}

interface FeedbackForm {
  kind: (typeof feedbackKinds)[number];
  rating: number;
  area: (typeof feedbackAreas)[number];
  text: string;
  contactAllowed: boolean;
}

/**
 * Outlook Help › Feedback (P-MAIL-17, docs/00 D47): goes to the organisation's administrators (BlueAdmin › Product feedback). The
 * person is named only when they tick "may contact me"; no screenshot, file or device log is sent.
 */
export function FeedbackDialog({ pathname }: { pathname: string }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const [open, setOpen] = useState(false);
  const [sending, setSending] = useState(false);
  const [form] = Form.useForm<FeedbackForm>();

  useEffect(() => {
    const show = () => {
      form.setFieldsValue({ kind: "PROBLEM", rating: 0, area: areaOf(location.pathname), text: "", contactAllowed: false });
      setOpen(true);
    };
    window.addEventListener(feedbackEvent, show);
    return () => window.removeEventListener(feedbackEvent, show);
  }, [form, pathname]);

  const send = async () => {
    const v = await form.validateFields().catch(() => null); // the field says what is missing
    if (!v) return;
    setSending(true);
    try {
      await api.post("/api/v1/me/feedback", {
        kind: v.kind, rating: v.rating > 0 ? v.rating : null, text: v.text.trim(), area: v.area, platform: "web", appVersion: version,
        contactAllowed: v.contactAllowed,
      });
      message.success(t("feedback.sent"));
      setOpen(false);
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
    } finally {
      setSending(false);
    }
  };

  return (
    <Modal open={open} title={t("feedback.title")} onCancel={() => setOpen(false)} onOk={() => void send()} okText={t("feedback.send")}
      confirmLoading={sending} width="min(560px, 96vw)" destroyOnHidden afterOpenChange={(o) => focusField(o, "textarea")}>
      <Typography.Paragraph type="secondary">{t("feedback.intro")}</Typography.Paragraph>
      <Form form={form} layout="vertical" requiredMark={false}>
        <Form.Item name="kind" label={t("feedback.kind")}>
          <Radio.Group optionType="button" options={feedbackKinds.map((k) => ({ value: k, label: t(`feedback.kinds.${k}`) }))} />
        </Form.Item>
        <Form.Item name="rating" label={t("feedback.rating")}>
          <Rate aria-label={t("feedback.rating")} character={({ index = 0 }) => <StarFilled aria-label={t("feedback.stars", { n: index + 1 })} />} />
        </Form.Item>
        <Form.Item name="area" label={t("feedback.area")}>
          <Select aria-label={t("feedback.area")} options={feedbackAreas.map((a) => ({ value: a, label: t(`feedback.areas.${a}`) }))} />
        </Form.Item>
        <Form.Item name="text" label={t("feedback.text")}
          rules={[{ validator: (_, v: string | undefined) => (v && v.trim() ? Promise.resolve() : Promise.reject(new Error(t("feedback.textRequired")))) }]}>
          <Input.TextArea rows={5} maxLength={feedbackMaxText} showCount aria-label={t("feedback.text")} placeholder={t("feedback.textHint")} />
        </Form.Item>
        <Form.Item name="contactAllowed" valuePropName="checked" extra={t("feedback.contactHelp")}>
          <Checkbox>{t("feedback.contact")}</Checkbox>
        </Form.Item>
      </Form>
    </Modal>
  );
}
