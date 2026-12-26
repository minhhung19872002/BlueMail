import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import dayjs from "dayjs";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { CalendarPage } from "./CalendarPage";
import { eventColors } from "./calendarView";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

Element.prototype.scrollTo ??= (() => undefined) as typeof Element.prototype.scrollTo;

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

  it("keeps the event being written when the window gets wide enough for the side pane", async () => {
    const heard: ((e: MediaQueryListEvent) => void)[] = [];
    let wide = false;
    vi.spyOn(window, "matchMedia").mockImplementation((query) => ({
      get matches() { return wide; }, media: query, addListener: (f: (e: MediaQueryListEvent) => void) => heard.push(f), removeListener: () => undefined,
      addEventListener: (_: string, f: (e: MediaQueryListEvent) => void) => heard.push(f), removeEventListener: () => undefined }) as unknown as MediaQueryList);
    vi.spyOn(api, "get").mockImplementation((async (path: string) => path === "/api/v1/me/settings" ? null : path.includes("/shares") ? { mine: [], withMe: [] } : []) as typeof api.get);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><CalendarPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(await screen.findByText(en.calendar.newEvent));
    fireEvent.change(await screen.findByLabelText(en.calendar.fields.title), { target: { value: "Board" } });
    expect(document.querySelector(".bm-cal-side")).toBeNull();
    wide = true;
    act(() => heard.forEach((f) => f({ matches: true } as MediaQueryListEvent)));
    await waitFor(() => expect(document.querySelector(".bm-cal-side")).toBeTruthy());
    expect((screen.getByLabelText(en.calendar.fields.title) as HTMLInputElement).value).toBe("Board");
  }, 30_000);

  const open = async (more: object, button = en.calendar.edit) => {
    const at = dayjs().hour(12).minute(0).second(0).millisecond(0);
    const event = { id: "e1", uid: "e1", summary: "Audit", location: null, description: null, start: at.toISOString(), end: at.add(1, "hour").toISOString(), allDay: false, timeZone: "UTC",
      recurrenceRule: null, recurring: false, isOrganizer: true, organizerEmail: null, organizerName: null, attendees: [], myResponse: null, status: "CONFIRMED", reminderMinutes: null,
      color: "blue", showAs: "BUSY", private: false, ...more };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => path === "/api/v1/me/settings" ? null
      : path.includes("/shares") ? { mine: [], withMe: [] } : /\/calendar\/events/.test(path) ? [event] : []) as typeof api.get);
    const put = vi.spyOn(api, "put").mockImplementation((async () => event) as typeof api.put);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><CalendarPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(await screen.findByText("Month"));
    fireEvent.click((await screen.findAllByText(/Audit/)).map((x) => x.closest<HTMLElement>(".bm-cal-chip")).find(Boolean)!);
    fireEvent.click(await screen.findByText(button));
    return { put, at };
  };

  it("editing the whole series from a later time keeps the times before it (BUG-651)", async () => {
    const first = dayjs().subtract(14, "day").hour(12).minute(0).second(0).millisecond(0);
    const { put } = await open({ recurring: true, recurrenceRule: "FREQ=WEEKLY;COUNT=4", seriesStart: first.toISOString() });
    fireEvent.click(await screen.findByText(en.calendar.editSeries));
    fireEvent.click(await screen.findByText(en.calendar.save));
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(put.mock.calls[0]![1]).toMatchObject({ start: first.toISOString(), end: first.add(1, "hour").toISOString(), recurrenceRule: "FREQ=WEEKLY;COUNT=4" });
  }, 30_000);

  it("a series made in another time zone keeps it when only its title changes (BUG-722)", async () => {
    const first = dayjs().subtract(14, "day").hour(12).minute(0).second(0).millisecond(0);
    const { put } = await open({ recurring: true, recurrenceRule: "FREQ=WEEKLY;COUNT=4", seriesStart: first.toISOString(), timeZone: "Europe/Berlin" });
    fireEvent.click(await screen.findByText(en.calendar.editSeries));
    fireEvent.change(await screen.findByLabelText(en.calendar.fields.title), { target: { value: "Audit 2" } });
    fireEvent.click(await screen.findByText(en.calendar.save));
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(put.mock.calls[0]![1]).toMatchObject({ summary: "Audit 2", timeZone: "Europe/Berlin" });
  }, 30_000);

  it("Esc at \"who gets the update\" does not mail every guest (BUG-650)", async () => {
    const { put } = await open({ attendees: [{ name: null, address: "an@x.test", response: null }, { name: null, address: "bi@x.test", response: null }] });
    await screen.findByText(en.calendar.save);
    fireEvent.click(document.querySelectorAll<HTMLElement>(".ant-select-selection-item-remove")[0]!);
    fireEvent.click(screen.getByText(en.calendar.save));
    const all = await screen.findByText(en.calendar.updates.all);
    fireEvent.keyDown(all.closest(".ant-modal-wrap") ?? all, { key: "Escape", keyCode: 27 });
    await new Promise((r) => setTimeout(r, 200));
    expect(put).not.toHaveBeenCalled();
    fireEvent.click(screen.getByText(en.calendar.updates.changed));
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(put.mock.calls[0]![1]).toMatchObject({ updateOnlyChanged: true });
  }, 30_000);

  it.each([true, false])("deleting a meeting one accepted tells its organizer unless told not to (BUG-730): %s", async (tell) => {
    const del = vi.spyOn(api, "delete").mockImplementation((async () => true) as typeof api.delete);
    await open({ isOrganizer: false, organizerEmail: "boss@x.test", organizerName: "Boss", myResponse: "ACCEPTED", end: dayjs().add(1, "day").toISOString() }, en.calendar.delete);
    const box = await screen.findByLabelText(en.calendar.deleteTell.replace("{name}", "Boss"));
    if (!tell) fireEvent.click(box);
    fireEvent.click(box.closest(".ant-modal-confirm")!.querySelector(".ant-btn-dangerous")!);
    await waitFor(() => expect(del).toHaveBeenCalledWith("/api/v1/calendar/events/e1" + (tell ? "?decline=true" : "")));
  }, 30_000);
});
