import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import dayjs from "dayjs";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import { MeContext } from "../../session";
import { CalendarPage } from "./CalendarPage";
import { eventColors } from "./calendarView";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

describe("CalendarPage", () => {
  it("colours events by the person's rules also when the settings come after the events (BUG-636)", async () => {
    let settings: (v: unknown) => void = () => undefined;
    const later = new Promise((r) => { settings = r; });
    const at = dayjs().hour(12).minute(0).second(0);
    const event = { id: "e1", uid: "e1", summary: "Audit", location: null, description: null, start: at.toISOString(), end: at.add(1, "hour").toISOString(), allDay: false, timeZone: "UTC",
      recurrenceRule: null, recurring: false, isOrganizer: true, organizerEmail: null, organizerName: null, attendees: [], myResponse: null, status: "CONFIRMED", reminderMinutes: null,
      color: "blue", showAs: "BUSY", private: false };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => path === "/api/v1/me/settings" ? later
      : path.includes("/shares") ? { mine: [], withMe: [] } : /\/calendar\/events/.test(path) ? [event] : []) as typeof api.get);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><CalendarPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(await screen.findByText("Month"));
    const chip = async () => (await screen.findAllByText(/Audit/)).map((x) => x.closest<HTMLElement>(".bm-cal-chip")).find(Boolean)!.style.borderInlineStartColor;
    const css = (hex: string) => { const d = document.createElement("i"); d.style.borderInlineStartColor = hex; return d.style.borderInlineStartColor; };
    expect(await chip()).toBe(css(eventColors.blue!));
    settings({ calendarFormatting: [{ field: "SUBJECT", contains: "audit", color: "red", enabled: true }], workDays: [1, 2, 3, 4, 5], theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 5 });
    await waitFor(async () => expect(await chip()).toBe(css(eventColors.red!)));
  }, 30_000);
});
