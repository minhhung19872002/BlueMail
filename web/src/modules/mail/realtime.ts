import { useEffect, useRef } from "react";
import { HubConnectionBuilder, HubConnectionState, LogLevel } from "@microsoft/signalr";
import { useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { accessToken, CsrfHeader, isBff } from "../../auth/auth";
import { config } from "../../config";
import { getChanges, mailKeys } from "./mailApi";
import { useSettings } from "../settings/settingsApi";

/**
 * Live mailbox (PROMPT 6.2): the hub only says "mailbox X changed"; the client then asks /mail/changes since the
 * last modseq it knows and refreshes what changed. After a reconnect the same call catches up, so a dropped
 * connection never loses a change and never reloads the whole mailbox.
 */
export function useMailboxLive(): void {
  const qc = useQueryClient();
  const { t } = useTranslation();
  const since = useRef<number | null>(null);
  const tRef = useRef(t);
  tRef.current = t;

  // Outlook "Play a sound" when new mail arrives (read through a ref: the connection lives across renders).
  const soundRef = useRef(false);
  soundRef.current = useSettings()?.newMailSound === true;
  useEffect(() => {
    let disposed = false;
    const conn = new HubConnectionBuilder()
      // bff: the hub uses the same session cookie as every request (docs/13 3.3).
      .withUrl(config().apiBase + "/hubs/mail", isBff() ? { headers: { [CsrfHeader]: "1" } } : { accessTokenFactory: async () => (await accessToken()) ?? "" })
      .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
      .configureLogging(LogLevel.Warning)
      .build();

    const catchUp = async (added: boolean) => {
      if (since.current === null) {
        since.current = (await getChanges(Number.MAX_SAFE_INTEGER)).highestModseq;
        return;
      }
      const c = await getChanges(since.current);
      since.current = c.highestModseq;
      await qc.invalidateQueries({ queryKey: mailKeys.lists });
      await qc.invalidateQueries({ queryKey: mailKeys.labels });
      const threads = new Set(c.changed.map((x) => x.threadId));
      for (const id of threads) await qc.invalidateQueries({ queryKey: mailKeys.thread(id) });
      if (c.tooOld || c.removed.length > 0) await qc.invalidateQueries({ queryKey: ["thread"] });
      if (added && soundRef.current) chime();
      if (added && document.hidden && "Notification" in window && Notification.permission === "granted") {
        // Content-free: the notification never shows sender or subject on a locked screen.
        new Notification(tRef.current("mail.notifyTitle"), { body: tRef.current("mail.notifyBody"), tag: "bm-new-mail" });
      }
    };

    conn.on("mailboxChanged", (e: { kind: string }) => void catchUp(e.kind === "message.added"));
    conn.onreconnected(async () => {
      await conn.invoke("Subscribe", null);
      await catchUp(false);
    });

    (async () => {
      try {
        await catchUp(false);
        await conn.start();
        if (disposed) return;
        await conn.invoke("Subscribe", null);
      } catch {
        // The list still works without live updates; the next navigation refetches.
      }
    })();

    return () => {
      disposed = true;
      if (conn.state !== HubConnectionState.Disconnected) void conn.stop();
    };
  }, [qc]);
}

/** A short two-note chime made with Web Audio (no sound file to load); silent where audio is not allowed yet. */
export function chime(): void {
  try {
    const Ctx = window.AudioContext ?? (window as unknown as { webkitAudioContext?: typeof AudioContext }).webkitAudioContext;
    if (!Ctx) return;
    const ctx = new Ctx();
    [880, 1320].forEach((freq, i) => {
      const osc = ctx.createOscillator();
      const gain = ctx.createGain();
      osc.frequency.value = freq;
      const at = ctx.currentTime + i * 0.12;
      gain.gain.setValueAtTime(0.0001, at);
      gain.gain.exponentialRampToValueAtTime(0.15, at + 0.02);
      gain.gain.exponentialRampToValueAtTime(0.0001, at + 0.25);
      osc.connect(gain).connect(ctx.destination);
      osc.start(at);
      osc.stop(at + 0.3);
    });
    window.setTimeout(() => void ctx.close(), 1000);
  } catch {
    // No audio: nothing to do.
  }
}

