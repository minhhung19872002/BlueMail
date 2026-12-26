import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { CalendarPage } from "./CalendarPage";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;
HTMLElement.prototype.scrollTo ??= () => undefined;

afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); });

const base = { id: "e1", uid: "e1", summary: "Audit", location: null, description: null, start: "2027-01-12T15:00:00Z", end: "2027-01-12T16:00:00Z", allDay: false, timeZone: "America/New_York",
  recurrenceRule: null as string | null, recurring: false, isOrganizer: true, organizerEmail: null, organizerName: null, attendees: [], myResponse: null, status: "CONFIRMED", reminderMinutes: null,
  color: "blue", showAs: "BUSY", private: false };

/** The editor of an event on Tuesday 12 January 2027, 10:00 in New York, opened on 26 December. */
async function edit(more: Partial<typeof base> & { seriesStart?: string }, weekStart = 1, timeZone = "America/New_York") {
  vi.useFakeTimers({ toFake: ["Date"], now: new Date(more.recurring ? "2027-01-12T12:00:00Z" : "2026-12-26T12:00:00Z") });
  const event = { ...base, ...more };
  vi.spyOn(api, "get").mockImplementation((async (path: string) => path === "/api/v1/me/settings" ? null
    : path.includes("/shares") ? { mine: [], withMe: [] } : /\/calendar\/events/.test(path) ? [event] : []) as typeof api.get);
  const put = vi.spyOn(api, "put").mockImplementation((async () => event) as typeof api.put);
  const me = { email: "me@x.test", locale: "en", timeZone, hourCycle: null, weekStart, permissions: [], domains: [] } as unknown as Me;
  render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><CalendarPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  fireEvent.click(await screen.findByText(en.calendar.views.month));
  if (!more.recurring) fireEvent.click(screen.getByLabelText(en.calendar.next));
  await waitFor(() => expect(document.querySelector(".bm-cal-chip")).not.toBeNull());
  fireEvent.click(document.querySelector<HTMLElement>(".bm-cal-chip")!);
  fireEvent.click(await screen.findByText(en.calendar.edit));
  if (more.recurring) fireEvent.click(await screen.findByText(en.calendar.editSeries));
  await screen.findByLabelText(en.calendar.fields.title);
  return put;
}

const dialog = () => screen.queryAllByText(en.tasks.repeat.customTitle).find((x) => x.classList.contains("ant-modal-title"));
async function customRepeat() {
  fireEvent.mouseDown(screen.getByRole("combobox", { name: en.calendar.fields.repeat }));
  fireEvent.click([...document.querySelectorAll(".ant-select-item-option-content")].find((x) => x.textContent === en.calendar.repeat.dialog)!);
  await waitFor(() => expect(dialog()).toBeTruthy());
}
const dialogOk = () => fireEvent.click(dialog()!.closest(".ant-modal-container, .ant-modal-content")!.querySelector(".ant-modal-footer .ant-btn-primary")!);
const save = () => fireEvent.click(screen.getAllByText(en.calendar.save).map((x) => x.closest("button")!).pop()!);
const rule = (put: { mock: { calls: unknown[][] } }) => (put.mock.calls[0]![1] as { recurrenceRule: string }).recurrenceRule;

describe("the end of a repeating event", () => {
  it("is offered a month after the event begins, not a month from today", async () => {
    const put = await edit({});
    await customRepeat();
    fireEvent.click(screen.getByRole("radio", { name: en.tasks.repeat.endBy }));
    dialogOk();
    save();
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(rule(put)).toBe("FREQ=WEEKLY;UNTIL=20270213T045959Z"); // 12 February, in New York
  }, 30_000);

  it("before its first time is refused: the event would be nowhere to be seen", async () => {
    // Every Monday until Friday 15 January, from a Tuesday: no such Monday.
    const put = await edit({ recurring: true, recurrenceRule: "FREQ=WEEKLY;BYDAY=MO;UNTIL=20270116T045959Z", seriesStart: base.start });
    save();
    expect(await screen.findByText(en.calendar.repeat.endsBefore)).toBeTruthy();
    expect(put).not.toHaveBeenCalled();
  }, 30_000);

  it("stays on its day when the event becomes an all-day one", async () => {
    const put = await edit({ recurring: true, recurrenceRule: "FREQ=DAILY;UNTIL=20270116T045959Z", seriesStart: base.start }); // 15 January, in New York
    fireEvent.click(screen.getAllByRole("switch")[0]!);
    save();
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(rule(put)).toBe("FREQ=DAILY;UNTIL=20270115T235959Z");
  }, 30_000);

  it("is the day of the last meeting for somebody in another time zone than the one it was made in", async () => {
    // Until the end of 15 January in New York. The last one, there at 10:00, is at 22:00 in Hanoi on the same day; the end of that day is on the 16th.
    const recurring = { recurring: true, recurrenceRule: "FREQ=DAILY;UNTIL=20270116T045959Z" };
    const put = await edit({ ...recurring, seriesStart: base.start }, 1, "Asia/Ho_Chi_Minh");
    const dialogDay = async () => { await customRepeat(); return dialog()!.closest(".ant-modal")!.querySelector<HTMLInputElement>(".ant-picker input")!.value; };
    expect(await dialogDay()).toBe("2027-01-15");
    // Taken over unchanged it adds no meeting: 23:59 on the 15th in Hanoi, before the one of the 16th at 15:00 UTC.
    dialogOk();
    save();
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(rule(put)).toBe("FREQ=DAILY;UNTIL=20270115T165959Z");
  }, 30_000);
});

describe("every second week", () => {
  it.each([[0, ";WKST=SU"], [1, ""]])("is counted in the person's own weeks (first day %s)", async (weekStart, wkst) => {
    const put = await edit({}, weekStart);
    await customRepeat();
    fireEvent.change(screen.getByLabelText(en.tasks.repeat.interval), { target: { value: "2" } });
    for (const d of ["Sun", "Mon"]) fireEvent.click(screen.getByRole("checkbox", { name: d }));
    dialogOk();
    save();
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(rule(put)).toBe("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,SU" + wkst);
  }, 30_000);
});
