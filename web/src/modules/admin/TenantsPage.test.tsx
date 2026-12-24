import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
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
