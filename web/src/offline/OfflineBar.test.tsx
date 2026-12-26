import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, render } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { offlineMail } from "./instance";
import { OfflineBar } from "./OfflineBar";
import "../i18n";
import "../testCleanup";

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe("OfflineBar", () => {
  it("sends what waited when the server answers again although the browser never lost its network", async () => {
    vi.spyOn(offlineMail, "usable", "get").mockReturnValue(true);
    const start = vi.spyOn(offlineMail, "start").mockResolvedValue(undefined);
    const qc = new QueryClient();
    const refreshed = vi.spyOn(qc, "invalidateQueries");
    render(<QueryClientProvider client={qc}><App><OfflineBar /></App></QueryClientProvider>);
    await act(async () => undefined);
    expect(start).toHaveBeenCalledTimes(1);

    // The server restarts: a request fails, the copy answers; then a request gets through again.
    await act(async () => offlineMail.setOffline(true));
    const now = { ...offlineMail.snapshot(), offline: false, pending: 1 };
    const waiting = vi.spyOn(offlineMail, "snapshot").mockReturnValue(now);
    refreshed.mockClear();
    await act(async () => offlineMail.setOffline(false));
    expect(start).toHaveBeenCalledTimes(2);
    expect(refreshed).toHaveBeenCalled();
    waiting.mockRestore();
  });

  it("asks again every few minutes while the copy answers", async () => {
    vi.useFakeTimers();
    vi.spyOn(offlineMail, "usable", "get").mockReturnValue(true);
    const start = vi.spyOn(offlineMail, "start").mockResolvedValue(undefined);
    vi.spyOn(offlineMail, "sync").mockResolvedValue(undefined);
    render(<QueryClientProvider client={new QueryClient()}><App><OfflineBar /></App></QueryClientProvider>);
    await act(async () => offlineMail.setOffline(true));
    start.mockClear();
    await act(async () => { await vi.advanceTimersByTimeAsync(5 * 60_000); });
    expect(start).toHaveBeenCalledTimes(1);
    await act(async () => offlineMail.setOffline(false));
  });
});
