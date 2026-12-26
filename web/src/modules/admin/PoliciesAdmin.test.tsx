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
import { PoliciesAdmin } from "./PoliciesAdmin";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const rule = { id: "r1", name: "Old rule", direction: "INBOUND", sortOrder: 1, isEnabled: true,
  condition: { senderContains: "boss@x.test", recipientContains: null, subjectContains: null, hasAttachment: null }, action: { type: "BCC", address: "archive@x.test" } };

describe("inbox tab rules", () => {
  it("a double click adds one rule (BUG-753)", async () => {
    vi.spyOn(api, "get").mockImplementation((async () => []) as typeof api.get);
    const post = vi.spyOn(api, "post").mockImplementation((() => new Promise(() => undefined)) as typeof api.post);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><PoliciesAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    const domain = await screen.findByLabelText(en.admin.categories.fromDomain);
    fireEvent.change(domain, { target: { value: "shop.test" } });
    const add = domain.closest(".ant-space-compact")!.querySelector("button")!;
    fireEvent.click(add);
    fireEvent.click(add);
    expect(post).toHaveBeenCalledTimes(1);
  }, 30_000);
});

describe("routing rules", () => {
  it("a new rule starts empty, without the conditions of the one looked at before (BUG-640)", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("routing") ? [rule] : [])) as typeof api.get);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><PoliciesAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(await screen.findByText("Old rule"));
    await waitFor(() => expect(screen.getByDisplayValue("boss@x.test")).toBeTruthy());
    fireEvent.click(screen.getByText(en.admin.routing.new));
    await waitFor(() => expect(screen.queryByDisplayValue("Old rule")).toBeNull());
    expect(screen.queryByDisplayValue("boss@x.test")).toBeNull();
    expect(screen.queryByDisplayValue("archive@x.test")).toBeNull();
  }, 30_000);

  it("a new rule is sent without an id: an empty one is no id the server can read, and every new rule was refused", async () => {
    vi.spyOn(api, "get").mockImplementation((async () => []) as typeof api.get);
    const post = vi.spyOn(api, "post").mockImplementation((async () => "r2") as typeof api.post);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><PoliciesAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(await screen.findByText(en.admin.routing.new));
    const field = (id: string, value: string) => fireEvent.change(document.querySelector<HTMLElement>(`.ant-modal #${id}`)!, { target: { value } });
    field("name", "Copy secrets");
    field("condition_subjectContains", "secret");
    field("action_address", "archive@x.test");
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-footer .ant-btn-primary")!);
    await waitFor(() => expect(post).toHaveBeenCalledTimes(1));
    expect(post.mock.calls[0]![1]).toMatchObject({ id: null, name: "Copy secrets", condition: { subjectContains: "secret" } });
  }, 30_000);

  it("asks before a rule is deleted (BUG-655)", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("routing") ? [rule] : [])) as typeof api.get);
    const del = vi.spyOn(api, "delete").mockImplementation((async () => undefined) as typeof api.delete);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><PoliciesAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click((await screen.findByText("Old rule")).closest("tr")!.querySelector("button")!);
    await screen.findAllByText(en.admin.ruleDeleteTitle.replace("{name}", "Old rule"));
    expect(del).not.toHaveBeenCalled();
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-confirm-btns .ant-btn-dangerous")!);
    await waitFor(() => expect(del).toHaveBeenCalledTimes(1));
  }, 30_000);
});

describe("direction of a routing rule", () => {
  it("made outgoing, an incoming-only action gives way to one that can be chosen", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("routing") ? [{ ...rule, action: { type: "QUARANTINE", address: null } }] : [])) as typeof api.get);
    const put = vi.spyOn(api, "put").mockImplementation((async () => "r1") as never);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><PoliciesAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(await screen.findByText("Old rule"));
    await waitFor(() => expect(screen.getByDisplayValue("Old rule")).toBeTruthy());
    fireEvent.mouseDown(document.querySelector<HTMLElement>(".ant-modal #direction")!.closest(".ant-select")!.querySelector(".ant-select-selector")!);
    fireEvent.click(await waitFor(() => { const e = document.querySelector<HTMLElement>(`.ant-select-item-option[title="${en.admin.routing.dir.OUTBOUND}"]`); expect(e).toBeTruthy(); return e!; }));
    const action = () => document.querySelector<HTMLElement>(".ant-modal #action_type")!.closest(".ant-select")!.textContent;
    await waitFor(() => expect(action()).toBe(en.admin.routing.a.BCC.replace("{address}", "…")));
    expect(put).not.toHaveBeenCalled();
  }, 30_000);
});

describe("a number of a policy", () => {
  it("cannot be saved empty: that took the default without a word", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("policies") ? [{ key: "max_message_size_mb", type: "int", default: 50, tenantValue: 25, unitValue: null }] : [])) as typeof api.get);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><PoliciesAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    const box = await screen.findByLabelText(en.admin.policies.k.max_message_size_mb);
    const save = box.closest("td")!.querySelector<HTMLButtonElement>("button.ant-btn")!;
    fireEvent.change(box, { target: { value: "30" } });
    expect(save.disabled).toBe(false);
    fireEvent.change(box, { target: { value: "" } });
    expect(save.disabled).toBe(true);
  }, 30_000);
});

describe("a list of a policy", () => {
  it("keeps what another administrator added since the page was opened", async () => {
    let stored = ["a.test"];
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("policies") ? [{ key: "org_block_list", type: "list", default: [], tenantValue: stored, unitValue: null }] : [])) as typeof api.get);
    const put = vi.spyOn(api, "put").mockImplementation((async () => true) as never);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><PoliciesAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    const box = await screen.findByRole("combobox", { name: en.admin.policies.k.org_block_list });
    stored = ["a.test", "b.test"];
    fireEvent.change(box, { target: { value: "c.test " } });
    const save = [...box.closest("td")!.querySelectorAll<HTMLButtonElement>("button.ant-btn")].pop()!;
    await waitFor(() => expect(save.disabled).toBe(false));
    fireEvent.click(save);
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(put.mock.calls[0]).toEqual(["/api/v1/admin/policies/org_block_list", { orgUnitId: null, value: ["a.test", "b.test", "c.test"] }]);
  }, 30_000);
});
