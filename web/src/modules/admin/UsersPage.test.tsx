import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api, ApiError } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { AdminPermission } from "./adminApi";
import { UserDrawer } from "./UserAdminParts";
import { UsersPage } from "./UsersPage";
import "../../i18n";
import "../../testCleanup";

vi.mock("../../config", () => ({ config: () => ({ blueIdPortal: "https://id.test" }) }));

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;

describe("people", () => {
  it("a link of the admin center to someone without BlueMail says so (BUG-738)", async () => {
    vi.spyOn(api, "get").mockImplementation((async (url: string) => {
      if (url.includes("/by-sub/")) throw new ApiError(404, "not_found", "Not found");
      return { items: [], total: 0, page: 1, pageSize: 50 };
    }) as typeof api.get);
    render(<MemoryRouter initialEntries={["/admin/users?sub=someone"]}><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><UsersPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    await screen.findByText(en.adminUsers.unknownPerson);
  }, 30_000);

  it("storage is shown in round numbers, and saving something else does not change it", async () => {
    const user = { id: "u1", email: "an@x.test", displayName: "An", status: "ACTIVE", isTenantAdmin: false, quotaBytes: 5_000_000_000, usedBytes: 0, orgUnitId: null, imapEnabled: true, aliases: [], recentLogins: [], lastLoginAt: null, hasMailbox: true };
    vi.spyOn(api, "get").mockImplementation((async (url: string) => (url.includes("/users/u1") ? user : [])) as typeof api.get);
    const sent: { quotaBytes: number; imapEnabled: boolean }[] = [];
    for (const m of ["put", "patch"] as const) vi.spyOn(api, m).mockImplementation((async (_: string, b: unknown) => { sent.push(b as (typeof sent)[number]); return true; }) as never);
    const admin = { ...me, permissions: Object.values(AdminPermission) } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={admin}><UserDrawer id="u1" onClose={() => undefined} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    const box = await screen.findByLabelText<HTMLInputElement>(en.admin.users.quotaGb);
    expect(box.value).toBe("4.657");
    fireEvent.click(screen.getByRole("switch"));
    fireEvent.click(screen.getByText(en.admin.save));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toMatchObject({ quotaBytes: 5_000_000_000, imapEnabled: false });
    fireEvent.change(box, { target: { value: "2" } });
    fireEvent.click(screen.getByText(en.admin.save));
    await waitFor(() => expect(sent).toHaveLength(2));
    expect(sent[1]!.quotaBytes).toBe(2 * 1024 ** 3);
  }, 30_000);
});
