import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render, screen } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, it, vi } from "vitest";
import { api, ApiError } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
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
});
