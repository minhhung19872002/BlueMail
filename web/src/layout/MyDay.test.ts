import { describe, expect, it } from "vitest";
import type { CalendarEvent } from "../modules/calendar/calendarApi";
import { eventsOfDay } from "./MyDay";

const tz = "Asia/Ho_Chi_Minh";
const ev = (id: string, start: string, end: string, allDay = false, status = "CONFIRMED") =>
  ({ id, start, end, allDay, status }) as CalendarEvent;

describe("My Day agenda", () => {
  it("lists the day's events in the user's zone, all-day first, cancelled left out", () => {
    const list = eventsOfDay([
      ev("late", "2026-11-29T08:00:00Z", "2026-11-29T09:00:00Z"), // 15:00 local
      ev("early", "2026-11-29T01:00:00Z", "2026-11-29T02:00:00Z"), // 08:00 local
      ev("allday", "2026-11-29T00:00:00Z", "2026-11-30T00:00:00Z", true),
      ev("yesterdayUtc", "2026-11-28T18:00:00Z", "2026-11-28T19:00:00Z"), // 01:00 on the 29th local
      ev("cancelled", "2026-11-29T03:00:00Z", "2026-11-29T04:00:00Z", false, "CANCELLED"),
      ev("tomorrow", "2026-11-29T18:00:00Z", "2026-11-29T19:00:00Z"), // 01:00 on the 30th local
    ], "2026-11-29", tz);
    expect(list.map((e) => e.id)).toEqual(["allday", "yesterdayUtc", "early", "late"]);
  });
});
