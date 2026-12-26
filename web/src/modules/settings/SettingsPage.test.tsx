import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import "../../i18n";
import "../../testCleanup";
import { MemoryRouter } from "react-router-dom";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import { MeContext } from "../../session";
import { SettingsPage } from "./SettingsPage";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;
vi.mock("../../config", () => ({ config: () => ({ apiBase: "", blueIdPortal: "https://id.test" }) }));

afterEach(() => vi.restoreAllMocks());

const settings = { theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 10, hoverActions: [], workDays: [1], workStartHour: 8, workEndHour: 17, calendarFormatting: [] };

describe("SettingsPage", () => {
  it("saves what was changed in the profile, not the language and time zone this page was opened with", async () => {
    const old = { id: "u", email: "an@x.test", displayName: "An", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1 } as unknown as Me;
    const now = { ...old, locale: "vi", timeZone: "Asia/Ho_Chi_Minh" }; // chosen on the phone since
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path === "/api/v1/me" ? now : path === "/api/v1/me/settings" ? settings : [])) as typeof api.get);
    const put = vi.spyOn(api, "put").mockResolvedValue(true);
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={old}><SettingsPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(await screen.findByRole("radio", { name: "24h" }));
    fireEvent.click(document.querySelector(".bm-settings-form > .ant-btn-primary")!);
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(put.mock.calls[0]).toEqual(["/api/v1/me/profile", { locale: "vi", timeZone: "Asia/Ho_Chi_Minh", hourCycle: "h23", weekStart: 1 }]);
  }, 30_000);

  it("showing or hiding a label keeps the name and colour another device has given it since", async () => {
    const label = { id: "l1", name: "Old", colorBg: null, colorText: null, systemKey: null, parentId: null, showInList: "SHOW", showInMessageList: true, unread: 0, total: 0 };
    let name = "Old";
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path === "/api/v1/me/settings" ? settings : path.includes("labels") ? { labels: [{ ...label, name, colorBg: name === "Old" ? null : "#112233" }] } : [])) as typeof api.get);
    const put = vi.spyOn(api, "put").mockResolvedValue(true);
    const me = { id: "u", email: "an@x.test", displayName: "An", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1 } as unknown as Me;
    render(<MemoryRouter initialEntries={["/settings?tab=labels"]}><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><SettingsPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    await screen.findByText("Old");
    name = "New";
    fireEvent.click(document.querySelector<HTMLElement>(".bm-settings-list input[type=checkbox]")!);
    await waitFor(() => expect(put).toHaveBeenCalledWith("/api/v1/mail/labels/l1", { name: "New", colorBg: "#112233", colorText: null, showInMessageList: false }));
  }, 30_000);

  it("writes working hours as the person's clock does", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path === "/api/v1/me/settings" ? settings : [])) as typeof api.get);
    const shown = async (locale: string, hourCycle: Me["hourCycle"]) => {
      const me = { id: "u", email: "an@x.test", displayName: "An", locale, timeZone: "Asia/Ho_Chi_Minh", hourCycle, weekStart: 1, permissions: [] } as unknown as Me;
      const view = render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><SettingsPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
      const box = await screen.findByRole("combobox", { name: "End" });
      fireEvent.mouseDown(box);
      const list = [...document.querySelectorAll(".ant-select-item-option-content")].map((x) => x.textContent);
      const now = box.closest(".ant-select")!.querySelector(".ant-select-selection-item")!.textContent;
      view.unmount();
      return [now, list[0]].map((x) => x!.replace("\u202f", " "));
    };
    expect(await shown("en", null)).toEqual(["5:00 PM", "9:00 AM"]);
    expect(await shown("en", "h23")).toEqual(["17:00", "09:00"]);
    expect(await shown("vi", null)).toEqual(["17:00", "09:00"]);
  }, 60_000);
});
