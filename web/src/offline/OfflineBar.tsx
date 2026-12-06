import { useEffect } from "react";
import { Alert, App } from "antd";
import { useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { offlineMail, useOffline } from "./instance";

/**
 * Keeps the offline copy (D32) in step while the app is open: syncs at start, every few minutes and when the connection
 * comes back (after sending what waited), and says so when the page works from the copy.
 */
export function OfflineBar() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const state = useOffline();

  useEffect(() => {
    const run = async () => {
      if (!navigator.onLine) return;
      const had = offlineMail.usable;
      await offlineMail.start();
      if (had) await qc.invalidateQueries();
    };
    void run();
    const online = () => {
      offlineMail.setOffline(false);
      void run();
    };
    const offline = () => {
      if (offlineMail.usable) offlineMail.setOffline(true);
    };
    window.addEventListener("online", online);
    window.addEventListener("offline", offline);
    const timer = window.setInterval(() => {
      if (navigator.onLine && offlineMail.usable) void offlineMail.sync();
    }, 5 * 60_000);
    return () => {
      window.removeEventListener("online", online);
      window.removeEventListener("offline", offline);
      window.clearInterval(timer);
    };
  }, [qc]);

  const kept = state.conversations > 0;
  useEffect(() => {
    if (!kept) return;
    // Loaded on demand otherwise: fetched as soon as there is a copy, so writing and previews work without a connection
    // (and the service worker keeps them for a start without one).
    void import("../modules/compose/MailEditor");
    void import("../modules/mail/PdfPreview");
  }, [kept]);

  useEffect(() => {
    if (state.conflicts === 0 && state.failedSends === 0) return;
    if (state.conflicts > 0) message.warning(t("offline.conflicts", { count: state.conflicts }), 8);
    if (state.failedSends > 0) message.error(t("offline.failedSends", { count: state.failedSends }), 8);
    offlineMail.clearNotices();
  }, [state.conflicts, state.failedSends, message, t]);

  if (!state.offline) return null;
  return (
    <Alert className="bm-banner bm-offline-banner" type="warning" showIcon role="status"
      message={state.pending > 0 ? t("offline.bannerPending", { count: state.pending }) : t("offline.banner")} />
  );
}
