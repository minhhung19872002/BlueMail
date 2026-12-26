import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import dayjs from "dayjs";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { CalendarPage } from "./CalendarPage";
import { rangeDays } from "./calendarMail";
import { layoutDay, step, visibleDays } from "./calendarView";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;
HTMLElement.prototype.scrollTo ??= () => undefined;

afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); });

// New York: summer time begins on Sunday 14 March 2027 and ends on Sunday 1 November 2026.
const tz = "America/New_York";
const day = new Intl.DateTimeFormat("en-CA", { timeZone: tz });

function open(now: string) {
  vi.useFakeTimers({ toFake: ["Date"], now: new Date(now) });
  const get = vi.spyOn(api, "get").mockImplementation((async (path: string) => path === "/api/v1/me/settings" ? null
    : path.includes("/shares") ? { mine: [], withMe: [] } : []) as typeof api.get);
  const me = { email: "me@x.test", locale: "en", timeZone: tz, hourCycle: null, weekStart: 0, permissions: [], domains: [] } as unknown as Me;
  render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><CalendarPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  return get;
}

describe("the calendar when the clock changes", () => {
  it("every shown day begins at its own midnight", () => {
    for (const at of ["2027-03-15 10:00", "2027-03-14 10:00", "2027-03-12 10:00", "2026-11-01 10:00", "2026-11-04 10:00"]) {
      for (const view of ["week", "month", "agenda"] as const) {
        for (const d of visibleDays(view, dayjs.tz(at, tz), 0)) {
          expect(day.format(d.toDate()), `${view} ${at}`).toBe(d.format("YYYY-MM-DD"));
          expect(day.format(new Date(d.valueOf() - 1)), `${view} ${at}`).not.toBe(d.format("YYYY-MM-DD"));
        }
      }
    }
    expect(day.format(step("day", dayjs.tz("2026-11-01", tz), 1).toDate())).toBe("2026-11-02");
    expect(day.format(step("day", dayjs.tz("2027-03-15", tz), -1).toDate())).toBe("2027-03-14");
  });

  it("the week asked for ends at midnight, not an hour before it", async () => {
    const get = open("2026-10-28T15:00:00Z");
    fireEvent.click(await screen.findByText(en.calendar.views.month));
    // The month grid ends with Saturday 7 November, in winter time.
    await waitFor(() => expect(get.mock.calls.map((c) => String(c[0])).filter((p) => p.includes("/calendar/events?")).pop())
      .toContain(`to=${encodeURIComponent("2026-11-08T05:00:00.000Z")}`));
  }, 30_000);

  it("the week of the change is headed with its own days", async () => {
    open("2027-03-16T15:00:00Z");
    await screen.findAllByRole("group");
    expect([...document.querySelectorAll(".bm-cal-week-day")].map((x) => x.textContent!.replace(/\D/g, ""))).toEqual(["14", "15", "16", "17", "18", "19", "20"]);
  }, 30_000);

  it("a mailed calendar covers whole days", () => {
    const [, to] = rangeDays("next30", dayjs.tz("2026-10-20 09:00", tz));
    expect(to.toISOString()).toBe("2026-11-19T05:00:00.000Z");
  });

  it("an event stands at the hour of the clock", () => {
    const at = (d: string, s: string, e: string) => layoutDay([{ start: s, end: e, allDay: false }], dayjs.tz(d, tz), tz)[0];
    expect(at("2027-03-14", "2027-03-14T14:00:00Z", "2027-03-14T15:00:00Z")).toMatchObject({ top: 600, height: 60 }); // 10:00-11:00
    expect(at("2026-11-01", "2026-11-01T15:00:00Z", "2026-11-01T16:00:00Z")).toMatchObject({ top: 600, height: 60 });
    expect(at("2026-11-01", "2026-11-02T04:30:00Z", "2026-11-02T06:00:00Z")).toMatchObject({ top: 1410, height: 30 }); // 23:30, over midnight
    expect(at("2027-03-14", "2027-03-14T03:00:00Z", "2027-03-14T14:00:00Z")).toMatchObject({ top: 0, height: 600 }); // since the evening before
  });

  it("a click on 10:00 makes an event at 10:00", async () => {
    open("2027-03-16T15:00:00Z");
    fireEvent.click((await screen.findAllByRole("group"))[0]!, { clientY: 480 });
    expect((await screen.findByLabelText<HTMLInputElement>(en.calendar.fields.start)).value).toBe("03/14/2027 10:00 AM");
  }, 30_000);
});
