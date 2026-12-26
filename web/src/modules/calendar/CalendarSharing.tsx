import { useRef, useState } from "react";
import { App, Button, Divider, Input, List, Modal, Select, Space, Typography, type InputRef } from "antd";
import { ShareAltOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { useAsk } from "../../useAsk";
import { useOnce } from "../../useOnce";
import { ApiError } from "../../api/client";
import { calendarApi, calendarKeys } from "./calendarApi";

/** Outlook "Share Calendar": who may see (or also change) my calendar. Colleagues only. */
export function CalendarSharing() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const [open, setOpen] = useState(false);
  const emailRef = useRef<InputRef>(null);
  const [email, setEmail] = useState("");
  const [permission, setPermission] = useState<"VIEW" | "EDIT">("VIEW");
  const shares = useQuery({ queryKey: [...calendarKeys.all, "shares"], queryFn: calendarApi.shares, enabled: open });
  // Publish Online: a secret ICS link for other calendar apps (shown once when made).
  const feed = useQuery({ queryKey: [...calendarKeys.all, "feed"], queryFn: calendarApi.feed, enabled: open });
  // Until the person chooses: what the link in use shows, or the first the organisation allows.
  const [chosen, setDetail] = useState<"BUSY" | "FULL" | null>(null);
  const allowed = feed.data?.allowed ?? [];
  const detail = chosen ?? (feed.data?.detail && allowed.includes(feed.data.detail) ? feed.data.detail : allowed[0] ?? "BUSY");
  const [busy, once] = useOnce();
  const ask = useAsk();
  const [link, setLink] = useState<string | null>(null);
  const publish = async (d: "BUSY" | "FULL" | null) => {
    // Every new link stops the one before it, in all the apps that follow it (BUG-672).
    if (feed.data?.active && !(await ask(t(d ? "calendar.publish.renew" : "calendar.publish.remove"), t("calendar.publish.stops"),
      t(d ? "calendar.publish.renew" : "calendar.publish.remove")))) return;
    try {
      const r = await calendarApi.publish(d);
      qc.setQueryData([...calendarKeys.all, "feed"], r);
      setLink(r.url);
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
    }
  };
  const set = async (address: string, p: "VIEW" | "EDIT" | "NONE") => {
    try {
      qc.setQueryData([...calendarKeys.all, "shares"], await calendarApi.setShare(address, p));
      if (p !== "NONE") setEmail("");
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
    }
  };
  const permissions = [{ value: "VIEW", label: t("calendar.share.view") }, { value: "EDIT", label: t("calendar.share.edit") }];
  return (
    <>
      <Button icon={<ShareAltOutlined />} onClick={() => setOpen(true)}>{t("calendar.share.button")}</Button>
      {open && (
        <Modal open title={t("calendar.share.title")} onCancel={() => setOpen(false)} footer={null} destroyOnHidden
          // Focus starts in the dialog (the address to share with), so Esc closes it as in Outlook (BUG-125).
          afterOpenChange={(o) => { if (o) emailRef.current?.focus(); }}>
          <Typography.Paragraph type="secondary">{t("calendar.share.intro")}</Typography.Paragraph>
          <Space.Compact style={{ inlineSize: "100%" }}>
            <Input ref={emailRef} value={email} onChange={(e) => setEmail(e.target.value)} placeholder={t("calendar.share.email")} aria-label={t("calendar.share.email")}
              onPressEnter={() => email.trim() && void set(email.trim(), permission)} />
            <Select value={permission} onChange={setPermission} options={permissions} aria-label={t("calendar.share.permission")} style={{ minInlineSize: 120 }} />
            <Button type="primary" disabled={!email.trim()} onClick={() => void set(email.trim(), permission)}>{t("calendar.share.add")}</Button>
          </Space.Compact>
          <List className="bm-list-wrap" style={{ marginBlockStart: 12 }} dataSource={shares.data?.mine ?? []} locale={{ emptyText: t("calendar.share.none") }}
            renderItem={(s) => (
              <List.Item actions={[
                <Select key="p" size="small" value={s.permission} options={permissions} aria-label={t("calendar.share.permission")}
                  onChange={(v) => void set(s.email, v)} />,
                <Button key="x" size="small" type="link" danger onClick={() => void set(s.email, "NONE")}>{t("calendar.share.stop")}</Button>,
              ]}>
                <List.Item.Meta title={s.name} description={s.email} />
              </List.Item>
            )} />
          {(feed.data?.allowed.length ?? 0) > 0 && <>
          <Divider />
          <Typography.Title level={5}>{t("calendar.publish.title")}</Typography.Title>
          <Typography.Paragraph type="secondary">{t("calendar.publish.intro")}</Typography.Paragraph>
          <Space wrap>
            <Select value={detail} onChange={setDetail} aria-label={t("calendar.publish.detail")} style={{ minInlineSize: 200 }}
              options={[{ value: "BUSY", label: t("calendar.publish.busy") }, { value: "FULL", label: t("calendar.publish.full") }]
                .filter((o) => feed.data?.allowed.includes(o.value as "BUSY" | "FULL"))} />
            <Button loading={busy} onClick={() => void once(() => publish(detail))}>{feed.data?.active ? t("calendar.publish.renew") : t("calendar.publish.make")}</Button>
            {feed.data?.active && <Button danger type="link" disabled={busy} onClick={() => void once(() => publish(null))}>{t("calendar.publish.remove")}</Button>}
          </Space>
          {link && <Typography.Paragraph copyable={{ text: link }} className="bm-break-all" style={{ marginBlockStart: 8 }}>{link}</Typography.Paragraph>}
          {!link && feed.data?.active && <Typography.Paragraph type="secondary" style={{ marginBlockStart: 8 }}>{t("calendar.publish.active", { detail: t(feed.data.detail === "FULL" && feed.data.allowed.includes("FULL") ? "calendar.publish.full" : "calendar.publish.busy") })}</Typography.Paragraph>}
          </>}
        </Modal>
      )}
    </>
  );
}
