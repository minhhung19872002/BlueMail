import { useEffect, useRef, useState } from "react";
import { Alert, Button, Space } from "antd";
import { CloseOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { api } from "../api/client";
import { useMe } from "../session";

/** A message of the organisation to its people (P-MAIL-25, BlueAdmin contract 2.6): plain text. */
export interface OrgMessage {
  id: string;
  title: string;
  body: string;
  buttonText: string | null;
  buttonUrl: string | null;
  urgent: boolean;
  endAt: string | null;
}

export const orgMessagesApi = {
  list: (locale: string) => api.get<{ items: OrgMessage[] }>(`/api/v1/me/org-messages?locale=${encodeURIComponent(locale)}`).then((r) => r.items),
  /** Lost when it does not arrive: BlueAdmin counts, nothing here depends on it. */
  report: (id: string, event: "SHOWN" | "CLICKED" | "DISMISSED") =>
    void api.post(`/api/v1/me/org-messages/${encodeURIComponent(id)}/events`, { event }).catch(() => undefined),
};

const FiveMinutes = 5 * 60_000;

/**
 * The messages at the top of the page, one at a time (urgent ones come first). What was closed is remembered by BlueAdmin only: it may
 * bring a message back after some days. No BlueAdmin, no answer, no connection: nothing shows.
 */
export function OrgMessages() {
  const { t, i18n } = useTranslation();
  const me = useMe();
  const qc = useQueryClient();
  const queryKey = ["me", "org-messages", i18n.language];
  const q = useQuery({
    queryKey,
    queryFn: () => orgMessagesApi.list(i18n.language),
    enabled: me.launcherTiles === true,
    staleTime: FiveMinutes,
    refetchInterval: FiveMinutes,
    retry: false,
  });
  const [now, setNow] = useState(() => Date.now());
  const [at, setAt] = useState(0);
  const list = q.isError ? [] : (q.data ?? []).filter((m) => m.endAt === null || Date.parse(m.endAt) > now);
  const shown = list.length > 0 ? list[at % list.length] : undefined;

  // Over at its time, also on a page nobody touches.
  const next = Math.min(...list.map((m) => (m.endAt === null ? Infinity : Date.parse(m.endAt))));
  useEffect(() => {
    if (!Number.isFinite(next)) return;
    const timer = window.setTimeout(() => setNow(Date.now()), Math.min(Math.max(next - Date.now(), 0) + 50, 2 ** 31 - 1));
    return () => window.clearTimeout(timer);
  }, [next, now]);

  // Seen means on a screen: not in a tab in the background.
  const told = useRef(new Set<string>());
  const id = shown?.id;
  useEffect(() => {
    if (id === undefined) return;
    const tell = () => {
      if (document.visibilityState !== "visible" || told.current.has(id)) return;
      told.current.add(id);
      orgMessagesApi.report(id, "SHOWN");
    };
    tell();
    document.addEventListener("visibilitychange", tell);
    return () => document.removeEventListener("visibilitychange", tell);
  }, [id]);

  if (!shown) return null;
  const close = () => {
    // An answer already on its way would bring it back.
    void qc.cancelQueries({ queryKey }).then(() => qc.setQueryData<OrgMessage[]>(queryKey, (old) => old?.filter((m) => m.id !== shown.id)));
    orgMessagesApi.report(shown.id, "DISMISSED");
  };
  return (
    <Alert key={shown.id} className="bm-banner bm-org-message" type={shown.urgent ? "warning" : "info"} showIcon role={shown.urgent ? "alert" : "status"}
      message={shown.title} description={shown.body || undefined}
      closable={{ closeIcon: <CloseOutlined />, "aria-label": t("common.close") }} onClose={close}
      action={(shown.buttonUrl !== null || list.length > 1) && (
        <Space wrap>
          {shown.buttonUrl !== null && (
            <Button size="small" type="primary" href={shown.buttonUrl} target="_blank" rel="noopener noreferrer"
              onClick={() => orgMessagesApi.report(shown.id, "CLICKED")}>{shown.buttonText}</Button>
          )}
          {list.length > 1 && (
            <Button size="small" onClick={() => setAt((at % list.length) + 1)}>{t("orgMessages.next", { at: (at % list.length) + 1, count: list.length })}</Button>
          )}
        </Space>
      )} />
  );
}
