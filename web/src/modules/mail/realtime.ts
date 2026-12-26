import { useEffect, useRef } from "react";
import { HubConnectionBuilder, HubConnectionState, LogLevel } from "@microsoft/signalr";
import { useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { CsrfHeader } from "../../auth/auth";
import { config } from "../../config";
import { useMailbox } from "../../store/mailbox";
import { getChanges, mailKeys } from "./mailApi";
import { useSettings } from "../settings/settingsApi";

/** The wait before each try to connect; the last one repeats: a page left open over a night has to be live again in the morning. */
const waits = [0, 2000, 5000, 10000, 30000];
const waitBefore = (tries: number) => waits[Math.min(tries, waits.length - 1)]!;

/**
 * Live mailbox (PROMPT 6.2): the hub only says "mailbox X changed"; the client then asks /mail/changes since the
 * last modseq it knows and refreshes what changed. After a reconnect the same call catches up, so a dropped
 * connection never loses a change and never reloads the whole mailbox.
 */
export function useMailboxLive(): void {
  const qc = useQueryClient();
  const { t } = useTranslation();
  const mailboxId = useMailbox((s) => s.mailboxId);
  const tRef = useRef(t);
  tRef.current = t;

  // Outlook "Play a sound" when new mail arrives (read through a ref: the connection lives across renders).
  const soundRef = useRef(false);
  soundRef.current = useSettings()?.newMailSound === true;
  useEffect(() => {
    let disposed = false;
    // Each mailbox counts its own changes. With a shared one open only the person's own was followed, by the other's numbers (BUG-541).
    let since: number | null = null;
    const conn = new HubConnectionBuilder()
      // bff: the hub uses the same session cookie as every request (docs/13 3.3).
      .withUrl(config().apiBase + "/hubs/mail", { headers: { [CsrfHeader]: "1" } })
      .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (c) => waitBefore(c.previousRetryCount) })
      .configureLogging(LogLevel.Warning)
      .build();

    const catchUp = async () => {
      if (since === null) {
        since = (await getChanges(Number.MAX_SAFE_INTEGER, mailboxId)).highestModseq;
        return;
      }
      const c = await getChanges(since, mailboxId);
      since = c.highestModseq;
      await qc.invalidateQueries({ queryKey: mailKeys.lists });
      await qc.invalidateQueries({ queryKey: mailKeys.labels });
      const threads = new Set(c.changed.map((x) => x.threadId));
      for (const id of threads) await qc.invalidateQueries({ queryKey: mailKeys.thread(id) });
      if (c.tooOld || c.removed.length > 0) await qc.invalidateQueries({ queryKey: ["thread"] });
    };
    /** New mail of the person's own mailbox is announced whichever is open. */
    const announce = () => {
      if (soundRef.current) chime();
      if (document.hidden && "Notification" in window && Notification.permission === "granted") {
        // Content-free: the notification never shows sender or subject on a locked screen.
        new Notification(tRef.current("mail.notifyTitle"), { body: tRef.current("mail.notifyBody"), tag: "bm-new-mail" });
      }
    };

    const subscribe = async () => {
      await conn.invoke("Subscribe", null);
      if (mailboxId !== null) await conn.invoke("Subscribe", mailboxId);
    };
    conn.on("mailboxChanged", (e: { mailboxId: string; kind: string }) => {
      const own = e.mailboxId !== mailboxId;
      if (own && e.kind === "message.added") announce();
      if (own === (mailboxId === null)) void catchUp().catch(() => undefined); // the next event, or the next page, brings it
    });
    conn.onreconnected(async () => {
      await subscribe();
      await catchUp();
    });

    void (async () => {
      for (let tries = 0; !disposed; tries++) {
        try {
          if (since === null) await catchUp();
          if (disposed) return;
          if (conn.state === HubConnectionState.Disconnected) await conn.start();
          if (disposed) {
            await conn.stop();
            return;
          }
          await subscribe();
          if (tries > 0) await catchUp();
          return;
        } catch {
          // The list still works without live updates meanwhile. (The automatic reconnect is for connections that were once made.)
          await new Promise((r) => setTimeout(r, waitBefore(tries + 1)));
        }
      }
    })();

    return () => {
      disposed = true;
      if (conn.state !== HubConnectionState.Disconnected) void conn.stop();
    };
  }, [qc, mailboxId]);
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

