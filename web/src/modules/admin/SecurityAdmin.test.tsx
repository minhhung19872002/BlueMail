import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import vietnamese from "../../i18n/locales/vi.json";
import { MeContext } from "../../session";
import { AdminPermission } from "./adminApi";
import { SecurityAdmin } from "./SecurityAdmin";
import i18n from "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
const page = () => render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><SecurityAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);

const settings = { spamThreshold: 5, rejectThreshold: 15, greylisting: true, suspiciousAttachments: "QUARANTINE", phishingReportAddress: null, lists: [] };
const held = (i: number) => ({ id: `q${i}`, createdAt: "2026-12-24T00:00:00Z", fromAddress: `p${i}@x.test`, envelopeFrom: null, subject: "s", reason: "suspicious_attachment", spamScore: 1, recipients: 1, status: "HELD", report: null });

describe("quarantine", () => {
  it("goes back to the page before when the last message of a page is released", async () => {
    const all = Array.from({ length: 51 }, (_, i) => held(i + 1));
    vi.spyOn(api, "get").mockImplementation((async (path: string) => {
      if (path.includes("spam")) return settings;
      const p = Number(new URL(path, "http://x").searchParams.get("page"));
      return { items: all.slice((p - 1) * 50, p * 50), total: all.length, page: p, pageSize: 50 };
    }) as typeof api.get);
    vi.spyOn(api, "post").mockImplementation((async () => { all.pop(); return true; }) as never);
    page();
    await screen.findByText("p1@x.test");
    fireEvent.click(document.querySelector<HTMLElement>(".ant-pagination-item-2")!);
    fireEvent.click((await screen.findByText("p51@x.test")).closest("tr")!.querySelector("button")!);
    await screen.findByText("p1@x.test");
  }, 30_000);
});

describe("why a message is in quarantine", () => {
  it.each(["spam_score", "suspicious_attachment", "routing_rule", "group_moderation"])("says %s in words", async (code) => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("spam") ? settings : { items: [{ ...held(1), reason: code }], total: 1 })) as typeof api.get);
    page();
    const tag = (await screen.findByText("p1@x.test")).closest("tr")!.querySelector(".ant-tag")!;
    expect(tag.textContent).toBe((en.admin.quarantine as unknown as { why: Record<string, string> }).why?.[code]);
  }, 30_000);
});

it("the spam score goes no higher than the server takes", async () => {
  vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("spam") ? settings : { items: [], total: 0 })) as typeof api.get);
  page();
  const box = await screen.findByLabelText<HTMLInputElement>(en.admin.spam.spamThreshold);
  fireEvent.change(box, { target: { value: "50" } });
  fireEvent.blur(box);
  expect(Number(box.value)).toBe(30);
}, 30_000);

it("a fraction typed as Vietnamese writes it is that fraction: \"7,5\" was read as 75", async () => {
  await i18n.changeLanguage("vi");
  try {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("spam") ? settings : { items: [], total: 0 })) as typeof api.get);
    const put = vi.spyOn(api, "put").mockResolvedValue(true);
    page();
    const box = await screen.findByLabelText(vietnamese.admin.spam.rejectThreshold);
    fireEvent.change(box, { target: { value: "7,5" } });
    fireEvent.blur(box);
    fireEvent.click(document.querySelector('button[type="submit"]')!);
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(put.mock.calls[0]![1]).toMatchObject({ rejectThreshold: 7.5 });
  } finally {
    await i18n.changeLanguage("en");
  }
}, 30_000);
