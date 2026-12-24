import { renderHook } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, describe, expect, it, vi } from "vitest";
import { settingsKey, useSaveSettings, type MailSettings } from "./settingsApi";
import "../../testCleanup";

vi.mock("../../config", () => ({ config: () => ({ apiBase: "" }) }));

afterEach(() => vi.unstubAllGlobals());

describe("useSaveSettings (BUG-529)", () => {
  it("sends only what changed, one change after the other", async () => {
    const stored: Record<string, unknown> = { externalImages: "ASK", readAsPlainText: false, trustContacts: false };
    const sent: { method: string; body: unknown }[] = [];
    let running = 0;
    vi.stubGlobal("fetch", async (_url: string, init: RequestInit) => {
      expect(++running).toBe(1);
      const body = JSON.parse(init.body as string) as Record<string, unknown>;
      sent.push({ method: init.method!, body });
      await new Promise((r) => setTimeout(r, sent.length === 1 ? 20 : 1));
      Object.assign(stored, body);
      running--;
      return new Response(JSON.stringify({ success: true, data: { ...stored } }), { status: 200 });
    });
    const qc = new QueryClient();
    // A page opened before another device chose "ASK".
    qc.setQueryData(settingsKey, { externalImages: "ALWAYS", readAsPlainText: false, trustContacts: false } as unknown as MailSettings);
    const { result } = renderHook(() => useSaveSettings(), { wrapper: ({ children }) => <QueryClientProvider client={qc}>{children}</QueryClientProvider> });
    await Promise.all([result.current({ readAsPlainText: true }), result.current({ trustContacts: true })]);
    expect(sent).toEqual([{ method: "PATCH", body: { readAsPlainText: true } }, { method: "PATCH", body: { trustContacts: true } }]);
    expect(qc.getQueryData(settingsKey)).toEqual({ externalImages: "ASK", readAsPlainText: true, trustContacts: true });
  });
});
