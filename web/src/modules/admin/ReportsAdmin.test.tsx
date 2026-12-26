import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { AdminPermission } from "./adminApi";
import { ReportsAdmin } from "./ReportsAdmin";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
const page = (who = me) => render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={who}><ReportsAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);

describe("reports", () => {
  it("offers the DMARC and TLS reports the server makes", async () => {
    const get = vi.spyOn(api, "get").mockImplementation((async (path: string) => ({ kind: /reports\/(\w+)/.exec(path)![1], from: "2026-11-24T00:00:00Z", to: "2026-12-24T00:00:00Z", columns: ["day"], rows: [], truncated: false, limit: 1 })) as typeof api.get);
    page();
    fireEvent.mouseDown(document.querySelector<HTMLElement>(".bm-report-select .ant-select-selector")!);
    await screen.findByText(en.admin.reports.k.TLS_REPORTS);
    fireEvent.click(screen.getByText(en.admin.reports.k.DMARC_REPORTS));
    await waitFor(() => expect(get.mock.calls.some(([p]) => p.includes("DMARC_REPORTS"))).toBe(true));
  }, 30_000);
});

describe("the chart of mail by day", () => {
  it("draws every day of a period of three months, the newest too", async () => {
    const day = (i: number) => new Date(Date.UTC(2026, 8, 25 + i)).toISOString().slice(0, 10);
    vi.spyOn(api, "get").mockImplementation((async () => ({ kind: "MAIL_BY_DAY", from: "2026-09-25T00:00:00Z", to: "2026-12-24T00:00:00Z", columns: ["day", "received"],
      rows: Array.from({ length: 90 }, (_, i) => [day(i), i]), truncated: false, limit: 50_000 })) as typeof api.get);
    page();
    await waitFor(() => expect(document.querySelector(".bm-chart")).toBeTruthy());
    const bars = document.querySelectorAll(".bm-chart-bar");
    expect(bars).toHaveLength(90);
    expect(bars[89]!.textContent).toBe(`${day(89)}: 89`);
  }, 30_000);
});

it("writes numbers in the person's language, whatever the browser's is", async () => {
  vi.spyOn(api, "get").mockImplementation((async () => ({ kind: "MAIL_BY_DAY", from: "2026-12-01T00:00:00Z", to: "2026-12-02T00:00:00Z", columns: ["day", "received"],
    rows: [["2026-12-01", 12345]], truncated: false, limit: 50_000 })) as typeof api.get);
  page({ ...me, locale: "vi" });
  expect(await screen.findByText("12.345", { selector: "td" })).toBeTruthy();
  expect(document.querySelector(".bm-chart-bar")!.textContent).toBe("2026-12-01: 12.345");
}, 30_000);
