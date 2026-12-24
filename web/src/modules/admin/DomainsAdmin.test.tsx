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
import { DomainsAdmin } from "./DomainsAdmin";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
const page = () => render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><DomainsAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);

const domain = { id: "d1", domain: "x.test", isPrimary: true, verified: true, aliasOf: null, mxOk: true, spfOk: true, dkimOk: true, dmarcOk: true, mtaStsOk: true,
  lastCheckedAt: null, dkimKeys: [], mailRouting: "AUTHORITATIVE", catchAllTarget: "all@x.test" };

describe("catch-all address", () => {
  it("saving without a change keeps it, clearing the box removes it (BUG-641)", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("/domains/") ? { domain, records: [] } : [domain])) as typeof api.get);
    const sent: unknown[] = [];
    for (const m of ["put", "post", "patch"] as const) vi.spyOn(api, m).mockImplementation((async (_: string, body: unknown) => { sent.push(body); return true; }) as never);
    page();
    fireEvent.click(await screen.findByText("x.test"));
    const box = await screen.findByLabelText(en.admin.domains.catchAll);
    fireEvent.click(box.parentElement!.querySelector("button")!);
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(Object.values(sent[0] as object)).toEqual(["all@x.test"]);
    fireEvent.change(box, { target: { value: "" } });
    fireEvent.click(box.parentElement!.querySelector("button")!);
    await waitFor(() => expect(sent).toHaveLength(2));
    expect(Object.values(sent[1] as object)).toEqual([null]);
  }, 30_000);
});
