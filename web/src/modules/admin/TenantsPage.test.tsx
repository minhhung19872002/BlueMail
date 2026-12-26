import { onlineManager, QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { Permission } from "../../api/types";
import { TenantsPage } from "./TenantsPage";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(Permission), domains: [] } as unknown as Me;
const page = () => render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><TenantsPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);

const tenant = { id: "t1", code: "acme", name: "Acme", kind: "CUSTOMER", status: "ACTIVE", plan: "std", domains: ["acme.test"], users: 5 };

describe("organisations", () => {
  it("one click does not stop the mail of a whole organisation: it asks first (BUG-646)", async () => {
    vi.spyOn(api, "get").mockImplementation((async () => ({ items: [tenant], total: 1 })) as typeof api.get);
    const put = vi.spyOn(api, "put").mockImplementation((async () => true) as typeof api.put);
    page();
    fireEvent.click(await screen.findByText(en.adminTenants.suspend));
    await screen.findAllByText(en.adminTenants.suspendTitle.replace("{name}", "Acme"));
    expect(put).not.toHaveBeenCalled();
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-confirm-btns .ant-btn-dangerous")!);
    await waitFor(() => expect(put).toHaveBeenCalledWith("/api/v1/admin/tenants/t1/status", { status: "SUSPENDED" }));
  }, 30_000);
});

describe("limits of an organisation", () => {
  it("an emptied limit is asked for at its field, not sent", async () => {
    const detail = { ...tenant, userLimit: 5, storageQuotaBytes: 1024 ** 3, outboundDailyLimit: 10, defaultLocale: "en", defaultTimeZone: "UTC", suspendTemporary: false, branding: "{}",
      usage: { users: 5, storageBytes: 0, received30d: 0, sent30d: 0, domains: [] } };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/tenants/t1") ? detail : { items: [tenant], total: 1 })) as typeof api.get);
    const put = vi.spyOn(api, "put").mockImplementation((async () => true) as typeof api.put);
    page();
    fireEvent.click(await screen.findByText("Acme"));
    for (const id of ["userLimit", "storageQuotaBytes"]) {
      const box = await waitFor(() => { const e = document.querySelector<HTMLInputElement>(`.ant-drawer #${id}`); expect(e).toBeTruthy(); return e!; });
      fireEvent.change(box, { target: { value: "" } });
      fireEvent.blur(box);
    }
    fireEvent.click(document.querySelector<HTMLElement>('.ant-drawer button[type="submit"]')!);
    await waitFor(() => expect(document.querySelectorAll(".ant-drawer .ant-form-item-explain-error")).toHaveLength(2));
    expect(put).not.toHaveBeenCalled();
  }, 30_000);

  it("storage is shown and typed in round numbers", async () => {
    const detail = { ...tenant, userLimit: 5, storageQuotaBytes: 1181116006, outboundDailyLimit: 10, defaultLocale: "en", defaultTimeZone: "UTC", suspendTemporary: false, branding: "{}",
      usage: { users: 5, storageBytes: 0, received30d: 0, sent30d: 0, domains: [] } };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/tenants/t1") ? detail : { items: [tenant], total: 1 })) as typeof api.get);
    const put = vi.spyOn(api, "put").mockImplementation((async () => true) as typeof api.put);
    page();
    fireEvent.click(await screen.findByText("Acme"));
    const box = await waitFor(() => { const e = document.querySelector<HTMLInputElement>(".ant-drawer #storageQuotaBytes"); expect(e).toBeTruthy(); return e!; });
    expect(box.value).toBe("1.1");
    fireEvent.change(box, { target: { value: "1.3" } });
    fireEvent.blur(box);
    expect(box.value).toBe("1.3");
    fireEvent.click(document.querySelector<HTMLElement>('.ant-drawer button[type="submit"]')!);
    await waitFor(() => expect(put).toHaveBeenCalledWith("/api/v1/admin/tenants/t1", expect.objectContaining({ storageQuotaBytes: Math.round(1.3 * 1024 ** 3) })));
  }, 30_000);
});

it("what is being typed stays when the figures of the organisation are read again", async () => {
  let received = 1;
  const detail = () => ({ ...tenant, userLimit: 5, storageQuotaBytes: 1024 ** 3, outboundDailyLimit: 10, defaultLocale: "en", defaultTimeZone: "UTC", suspendTemporary: false, branding: "{}",
    usage: { users: 5, storageBytes: 0, received30d: received, sent30d: 0, domains: [] } });
  vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/tenants/t1") ? detail() : { items: [tenant], total: 1 })) as typeof api.get);
  page();
  fireEvent.click(await screen.findByText("Acme"));
  fireEvent.change(await screen.findByLabelText(en.adminTenants.name), { target: { value: "Acme Group" } });
  received = 77;
  onlineManager.setOnline(false);
  onlineManager.setOnline(true);
  await screen.findByText(/77 received/, {}, { timeout: 5000 });
  expect((screen.getByLabelText(en.adminTenants.name) as HTMLInputElement).value).toBe("Acme Group");
}, 30_000);

it("an organisation opens with Tab and Enter, not only with a click", async () => {
  vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/tenants/t1") ? new Promise(() => undefined) : { items: [tenant], total: 1 })) as typeof api.get);
  page();
  const row = (await screen.findByText("Acme")).closest("tr")!;
  row.focus();
  expect(document.activeElement).toBe(row);
  fireEvent.keyDown(screen.getByText(en.adminTenants.suspend), { key: "Enter" }); // a button of the row is not the row
  expect(document.querySelector(".ant-drawer")).toBeNull();
  fireEvent.keyDown(row, { key: "Enter" });
  await waitFor(() => expect(document.querySelector(".ant-drawer")).toBeTruthy());
}, 30_000);
