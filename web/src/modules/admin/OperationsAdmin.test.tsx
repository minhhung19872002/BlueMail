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
import { OperationsAdmin } from "./OperationsAdmin";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
const page = () => render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><OperationsAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);

const row = (id: number, rcpt: string) => ({ id, rcpt, envelopeFrom: "a@x.test", status: "DEFERRED", attempts: 1, nextAttemptAt: "2026-12-24T00:00:00Z", lastResponse: "" });

describe("delivery queue", () => {
  it("cancels only what is on the screen: another filter lets go of the selection (BUG-642)", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) =>
      (path.includes("queue") ? (path.includes("other.test") ? { items: [row(2, "b@other.test")], total: 1 } : { items: [row(1, "a@one.test")], total: 1 }) : { items: [], total: 0 })) as typeof api.get);
    page();
    fireEvent.click(screen.getByText(en.admin.ops.queue));
    await screen.findByText("a@one.test");
    fireEvent.click(screen.getByRole("checkbox", { name: "a@one.test" }));
    const cancel = screen.getByText(en.admin.queue.cancel).closest("button")!;
    expect(cancel.disabled).toBe(false);
    fireEvent.change(screen.getByLabelText(en.admin.queue.domain), { target: { value: "other.test" } });
    await screen.findByText("b@other.test");
    expect(cancel.disabled).toBe(true);
  }, 30_000);

  it("stops mail only after asking (BUG-646)", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => ({ items: path.includes("queue") ? [row(1, "a@one.test")] : [], total: 1 })) as typeof api.get);
    const post = vi.spyOn(api, "post").mockImplementation((async () => 1) as typeof api.post);
    page();
    fireEvent.click(screen.getByText(en.admin.ops.queue));
    await screen.findByText("a@one.test");
    fireEvent.click(document.querySelector<HTMLElement>(".ant-table-tbody .ant-checkbox-input")!);
    fireEvent.click(screen.getByText(en.admin.queue.cancel));
    await screen.findAllByText(en.admin.queue.cancelTitle);
    expect(post).not.toHaveBeenCalled();
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-confirm-btns .ant-btn-dangerous")!);
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/admin/queue/cancel", { ids: [1] }));
  }, 30_000);
});

describe("sending health", () => {
  it("shows the server's percentages as they are: 1.2 is 1.2 %, not 120 %", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("health")
      ? { days: 7, delivered: 988, bounced: 12, complaints: 0, bounceRate: 1.2, domains: [{ domain: "one.test", delivered: 98, deferred: 0, bounced: 2, deliveryRate: 98 }], ipListings: [] }
      : { items: [], total: 0 })) as typeof api.get);
    page();
    fireEvent.click(screen.getByText(en.admin.ops.health));
    await screen.findByText("98%");
    screen.getByText("1.2%");
  }, 30_000);
});

describe("the last page of a list", () => {
  it("goes back to the page before when its last row is gone", async () => {
    const all = Array.from({ length: 51 }, (_, i) => ({ id: i + 1, address: `p${i + 1}@x.test`, reason: "MANUAL", detail: null, createdAt: "2026-12-24T00:00:00Z", expiresAt: null }));
    vi.spyOn(api, "get").mockImplementation((async (path: string) => {
      if (!path.includes("suppressions")) return { items: [], total: 0 };
      const page = Number(new URL(path, "http://x").searchParams.get("page"));
      return { items: all.slice((page - 1) * 50, page * 50), total: all.length, page, pageSize: 50 };
    }) as typeof api.get);
    vi.spyOn(api, "delete").mockImplementation((async () => { all.pop(); return true; }) as never);
    page();
    fireEvent.click(screen.getByText(en.admin.ops.suppressions));
    await screen.findByText("p1@x.test");
    fireEvent.click(document.querySelector<HTMLElement>(".ant-pagination-item-2")!);
    await screen.findByText("p51@x.test");
    fireEvent.click(screen.getByText(en.admin.suppressions.remove));
    await screen.findByText("p1@x.test");
  }, 30_000);
});

describe("message trace", () => {
  const hop = { id: 7, at: "2026-12-24T00:00:00Z", direction: "INBOUND", status: "DELIVERED", envelopeFrom: "a@y.test", rcpt: "new@x.test", messageId: null, size: 1, remoteIp: null, remoteHost: null, smtpResponse: null, spamScore: null };

  it("searching again finds what has arrived since", async () => {
    let items: object[] = [];
    vi.spyOn(api, "get").mockImplementation((async () => ({ items, total: items.length })) as typeof api.get);
    page();
    await waitFor(() => expect(document.querySelector(".ant-spin-spinning")).toBeNull());
    items = [hop];
    fireEvent.click(screen.getByText(en.admin.trace.search));
    await screen.findByText("new@x.test");
  }, 30_000);
});

describe("one message of the trace", () => {
  it("names its status in words, as the list does", async () => {
    const hop = { id: 7, at: "2026-12-24T00:00:00Z", direction: "INBOUND", status: "DEFERRED", envelopeFrom: "a@y.test", rcpt: "new@x.test", messageId: null, size: 1, remoteIp: null, remoteHost: null, smtpResponse: null, spamScore: null };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/trace/7") ? { row: hop, details: null, storedIn: [], queue: [] } : { items: [hop], total: 1 })) as typeof api.get);
    page();
    fireEvent.click(await screen.findByText("new@x.test"));
    await waitFor(() => expect(document.querySelector(".ant-drawer .ant-tag")?.textContent).toBe(en.admin.trace.st.DEFERRED));
  }, 30_000);

  it("mail between colleagues has no sender check and no spam score: a dash, not the word null", async () => {
    const hop = { id: 8, at: "2026-12-24T00:00:00Z", direction: "INTERNAL", status: "DELIVERED", envelopeFrom: "a@x.test", rcpt: "b@x.test", messageId: "m@x.test", size: 1, remoteIp: null, remoteHost: null, smtpResponse: null, spamScore: null };
    const copy = { mailbox: "b@x.test", labels: ["INBOX"], authResults: null, spamScore: null, spamReport: null };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/trace/8") ? { row: hop, details: null, storedIn: [copy], queue: [] } : { items: [hop], total: 1 })) as typeof api.get);
    page();
    fireEvent.click(await screen.findByText("b@x.test"));
    await screen.findByText(en.admin.trace.storedIn.replace("{mailbox}", "b@x.test"));
    expect(document.querySelector(".ant-drawer")!.textContent).not.toContain("null");
  }, 30_000);
});
