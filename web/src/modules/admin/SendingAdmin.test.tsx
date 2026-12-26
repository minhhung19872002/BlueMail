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
import { SendingAdmin } from "./SendingAdmin";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
const page = () => render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><SendingAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);

describe("IP pools", () => {
  it("a missing name is told at the field alone, not also as something that went wrong", async () => {
    vi.spyOn(api, "get").mockImplementation((async () => []) as typeof api.get);
    const post = vi.spyOn(api, "post");
    page();
    fireEvent.click(screen.getByText(en.admin.sending.addPool));
    fireEvent.click(await waitFor(() => { const e = document.querySelector<HTMLElement>(".ant-modal-footer .ant-btn-primary"); expect(e).toBeTruthy(); return e!; }));
    await waitFor(() => expect(document.querySelector(".ant-form-item-explain-error")).toBeTruthy());
    expect(document.querySelector(".ant-message-error")).toBeNull();
    expect(post).not.toHaveBeenCalled();
  }, 30_000);

  it("the default pool stays the default until another one is", async () => {
    const pool = (id: string, isDefault: boolean) => ({ id, name: id, kind: "SHARED", isDefault, tenants: 0, ips: [] });
    vi.spyOn(api, "get").mockImplementation((async (url: string) => (url.endsWith("/ip-pools") ? [pool("main", true), pool("spare", false)] : [])) as typeof api.get);
    page();
    const edit = await waitFor(() => { const b = screen.getAllByText(en.admin.sending.editPool); expect(b).toHaveLength(2); return b; });
    for (const [i, off] of [true, false].entries()) {
      fireEvent.click(edit[i]!);
      const box = await screen.findByRole<HTMLInputElement>("checkbox", { name: en.admin.sending.makeDefault });
      expect([box.checked, box.disabled]).toEqual([off, off]);
      fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-close")!);
      await waitFor(() => expect(screen.queryByRole("checkbox", { name: en.admin.sending.makeDefault })).toBeNull());
    }
  }, 30_000);
});
