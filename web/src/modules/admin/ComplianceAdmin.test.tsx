import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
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
