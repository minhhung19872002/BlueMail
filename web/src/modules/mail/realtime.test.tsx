import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderHook, waitFor } from "@testing-library/react";
import type { ReactNode } from "react";
import { describe, expect, it, vi } from "vitest";

vi.mock("../../config", () => ({ config: () => ({ apiBase: "" }) }));
vi.mock("../settings/settingsApi", () => ({ useSettings: () => undefined }));
const subscribed: (string | null)[] = [];
let retry: { nextRetryDelayInMilliseconds(c: { previousRetryCount: number; elapsedMilliseconds: number; retryReason: Error }): number | null } | number[] = [];
let start = () => Promise.resolve();
let push: (e: { mailboxId: string; kind: string }) => void = () => {};
vi.mock("@microsoft/signalr", () => ({
  HubConnectionState: { Disconnected: "Disconnected" },
  LogLevel: { Warning: 3 },
  HubConnectionBuilder: class {
    withUrl() { return this; }
    withAutomaticReconnect(p: typeof retry) { retry = p; return this; }
    configureLogging() { return this; }
    build() {
      return {
        state: "Disconnected", start: () => start(), stop: () => Promise.resolve(), onreconnected: () => {},
        on: (_: string, h: typeof push) => (push = h),
        invoke: (_: string, id: string | null) => { subscribed.push(id); return Promise.resolve(id ?? "own"); },
      };
    }
  },
}));

import { useMailbox } from "../../store/mailbox";
import { mailKeys } from "./mailApi";
import { useMailboxLive } from "./realtime";
import "../../testCleanup";

describe("live updates of a shared mailbox (BUG-541)", () => {
  it("follows the open mailbox, with that mailbox's own change numbers", async () => {
    const asked: string[] = [];
    vi.stubGlobal("fetch", (url: string) => {
      asked.push(url);
      return Promise.resolve(new Response(JSON.stringify({ success: true, data: { highestModseq: url.includes("team") ? 7 : 900, tooOld: false, changed: [], removed: [] } }), { status: 200 }));
    });
    useMailbox.getState().setMailbox(null);
    const qc = new QueryClient();
    const refreshed = vi.spyOn(qc, "invalidateQueries");
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={qc}>{children}</QueryClientProvider>;
    const { rerender } = renderHook(() => useMailboxLive(), { wrapper });
    await waitFor(() => expect(subscribed).toEqual([null]));

    useMailbox.getState().setMailbox("team");
    rerender();
    await waitFor(() => expect(subscribed).toContain("team"));
    asked.length = 0;
    push({ mailboxId: "team", kind: "message.added" });
    await waitFor(() => expect(refreshed).toHaveBeenCalledWith({ queryKey: mailKeys.lists }));
    expect(asked).toEqual(["/api/v1/mail/changes?sinceModseq=7&mailboxId=team"]);
    asked.length = 0;
    push({ mailboxId: "own", kind: "message.added" }); // nothing of the open list changed
    await new Promise((r) => setTimeout(r, 20));
    expect(asked).toEqual([]);
  });
});

describe("live updates after a long time without a connection", () => {
  const live = () => {
    vi.stubGlobal("fetch", () => Promise.resolve(new Response(JSON.stringify({ success: true, data: { highestModseq: 1, tooOld: false, changed: [], removed: [] } }), { status: 200 })));
    useMailbox.getState().setMailbox(null);
    subscribed.length = 0;
    const qc = new QueryClient();
    const refreshed = vi.spyOn(qc, "invalidateQueries");
    renderHook(() => useMailboxLive(), { wrapper: ({ children }: { children: ReactNode }) => <QueryClientProvider client={qc}>{children}</QueryClientProvider> });
    return refreshed;
  };

  it("never stops trying to connect again (a laptop that slept for an hour)", () => {
    live();
    const retryReason = new Error("closed");
    const delay = (previousRetryCount: number) => (Array.isArray(retry) ? retry[previousRetryCount] ?? null
      : retry.nextRetryDelayInMilliseconds({ previousRetryCount, elapsedMilliseconds: previousRetryCount * 30_000, retryReason }));
    expect(delay(0)).toBe(0);
    expect(delay(5)).toBe(30_000);
    expect(delay(500)).toBe(30_000);
  });

  it("tries again when the first connection fails, and then fetches what came meanwhile", async () => {
    let tries = 0;
    start = () => (++tries === 1 ? Promise.reject(new Error("502")) : Promise.resolve());
    const refreshed = live();
    await waitFor(() => expect(subscribed).toEqual([null]), { timeout: 5000 });
    await waitFor(() => expect(refreshed).toHaveBeenCalledWith({ queryKey: mailKeys.lists }));
    expect(tries).toBe(2);
  }, 10_000);
});
