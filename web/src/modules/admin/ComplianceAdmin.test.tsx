import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api, ApiError } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { AdminPermission } from "../../modules/admin/adminApi";
import { ComplianceAdmin } from "./ComplianceAdmin";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

describe("eDiscovery", () => {
  it("exports the search whose result is shown, not what is typed since (BUG-639)", async () => {
    vi.spyOn(api, "get").mockImplementation((async () => []) as typeof api.get);
    const post = vi.spyOn(api, "post").mockImplementation((async (path: string) => (path.endsWith("/search") ? { items: [], count: 5, countCapped: false } : "id")) as typeof api.post);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><ComplianceAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(screen.getByText("eDiscovery"));
    const box = await screen.findByLabelText("Search");
    fireEvent.change(box, { target: { value: "from:an@x.test" } });
    fireEvent.click(document.querySelector<HTMLElement>(".ant-input-search-button")!);
    await screen.findByText("5 messages found");
    fireEvent.change(box, { target: { value: "from:an@x.test subject:gia" } });
    fireEvent.click(screen.getByText("Export with manifest"));
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/admin/compliance/ediscovery/export", { query: "from:an@x.test", format: "MBOX" }));
  }, 30_000);
});

it("does not say that somebody deleted a draft BlueMail replaced (BUG-1041)", async () => {
  const hit = { mailbox: "a@x.test", receivedAt: "2026-12-27T01:00:00Z", from: "a@x.test", held: true };
  vi.spyOn(api, "get").mockImplementation((async () => []) as typeof api.get);
  vi.spyOn(api, "post").mockResolvedValue({ count: 3, countCapped: false, items: [
    { ...hit, messageId: "1", subject: "First words", hiddenFromUser: true, draft: true },
    { ...hit, messageId: "2", subject: "Thrown away", hiddenFromUser: true, draft: false },
    { ...hit, messageId: "3", subject: "Still written", hiddenFromUser: false, draft: true }] });
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
  render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><ComplianceAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  fireEvent.click(screen.getByText("eDiscovery"));
  await screen.findByLabelText("Search");
  fireEvent.click(document.querySelector<HTMLElement>(".ant-input-search-button")!);
  const row = async (subject: string) => (await screen.findByText(subject)).closest("tr")!.textContent;
  expect(await row("First words")).toContain(en.compliance.oldDraft);
  expect(await row("First words")).not.toContain(en.compliance.hidden);
  expect(await row("Thrown away")).toContain(en.compliance.hidden);
  expect(await row("Still written")).not.toContain(en.compliance.oldDraft);
}, 30_000);

it("counts one message as one message", async () => {
  vi.spyOn(api, "get").mockImplementation((async () => []) as typeof api.get);
  vi.spyOn(api, "post").mockResolvedValue({ items: [], count: 1, countCapped: false });
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
  render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><ComplianceAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  fireEvent.click(screen.getByText("eDiscovery"));
  await screen.findByLabelText("Search");
  fireEvent.click(document.querySelector<HTMLElement>(".ant-input-search-button")!);
  await screen.findByText("1 message found");
}, 30_000);

describe("retention rules", () => {
  const show = async (rule: object, units = async (): Promise<object[]> => []) => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/org-units") ? units() : path.endsWith("/retention") ? [{ id: "r1", name: "Old mail", action: "DELETE_AFTER", days: 365, query: null, orgUnitId: null,
      isEnabled: true, lastRunAt: null, lastRunDeleted: 0, ...rule }] : [])) as typeof api.get);
    const put = vi.spyOn(api, "put").mockImplementation((async () => "r1") as typeof api.put);
    const del = vi.spyOn(api, "delete").mockImplementation((async () => undefined) as typeof api.delete);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><ComplianceAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(screen.getByText(en.compliance.retention));
    return { put, del, row: (await screen.findByText("Old mail")).closest("tr")! };
  };
  const yes = () => fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-confirm-btns .ant-btn-dangerous")!);

  it("asks before a rule is deleted (BUG-655)", async () => {
    const { del, row } = await show({});
    fireEvent.click(row.querySelector("button")!);
    await screen.findAllByText(en.admin.ruleDeleteTitle.replace("{name}", "Old mail"));
    expect(del).not.toHaveBeenCalled();
    yes();
    await waitFor(() => expect(del).toHaveBeenCalledTimes(1));
  }, 30_000);

  it("asks before a rule starts to delete mail for good (BUG-655)", async () => {
    const { put, row } = await show({});
    fireEvent.click(row);
    fireEvent.click(await screen.findByText(en.admin.save));
    await screen.findAllByText(en.compliance.deleteAfterTitle);
    expect(put).not.toHaveBeenCalled();
    yes();
    await waitFor(() => expect(put).toHaveBeenCalledTimes(1));
  }, 30_000);

  it("a rule of a unit that is gone is not shown as one for everybody (BUG-655)", async () => {
    const { row } = await show({ orgUnitId: "u9" });
    await waitFor(() => expect(row.textContent).toContain(en.compliance.unknownUnit));
    expect(row.textContent).not.toContain(en.admin.policies.wholeOrg);
  }, 30_000);

  it("a rule of a unit is said to be one of a unit, for somebody who may not read the units", async () => {
    const { row } = await show({ orgUnitId: "u9" }, async () => { throw new ApiError(403, "forbidden", "No"); });
    await waitFor(() => expect(row.textContent).toContain(en.compliance.someUnit), { timeout: 15_000 });
    fireEvent.click(row);
    await screen.findByText(en.admin.save);
    expect(document.querySelector(".ant-modal")!.textContent).toContain(en.compliance.someUnit);
    expect(document.querySelector(".ant-modal")!.textContent).not.toContain("u9");
  }, 30_000);
});

describe("exports", () => {
  it("lists an eDiscovery export at once when the list was looked at just before", async () => {
    const exports: object[] = [];
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/exports") ? [...exports] : [])) as typeof api.get);
    vi.spyOn(api, "post").mockImplementation((async (path: string) => {
      if (path.endsWith("/search")) return { items: [], count: 5, countCapped: false };
      exports.push({ id: "x1", kind: "E_DISCOVERY", subject: null, query: "from:an@x.test", format: "MBOX", status: "DONE", total: 5, done: 5, sizeBytes: 1, sha256: null, error: null,
        createdAt: "2026-12-24T00:00:00Z", finishedAt: null, expiresAt: null });
      return "x1";
    }) as typeof api.post);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
    const client = new QueryClient({ defaultOptions: { queries: { staleTime: 30_000 } } }); // as main.tsx
    render(<MemoryRouter><QueryClientProvider client={client}><App><MeContext.Provider value={me}><ComplianceAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(screen.getByText(en.compliance.exports));
    await screen.findAllByText(en.export.none);
    fireEvent.click(screen.getByText(en.compliance.ediscovery));
    fireEvent.change(await screen.findByLabelText(en.compliance.query), { target: { value: "from:an@x.test" } });
    fireEvent.click(document.querySelector<HTMLElement>(".ant-input-search-button")!);
    fireEvent.click(await screen.findByText(en.compliance.export));
    await screen.findByText(en.compliance.exportQueued);
    fireEvent.click(screen.getByText(en.compliance.exports));
    await screen.findByText("from:an@x.test");
  }, 30_000);
});
