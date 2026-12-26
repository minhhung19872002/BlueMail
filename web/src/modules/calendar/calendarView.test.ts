import { describe, expect, it } from "vitest";
import dayjs from "dayjs";
import { dueReminders, eventDates, formatColor, showAsClass, layoutDay, reminderKey, repeatKind, repeatToRrule, ruleFor, rruleToRepeat, step, visibleDays, isoWeek } from "./calendarView";

const tz = "Asia/Ho_Chi_Minh";

describe("calendar views", () => {
  it("shows a week from the user's first day and a 6-week month grid", () => {
    const anchor = dayjs.tz("2026-11-26 10:00", tz); // Thursday
    expect(visibleDays("week", anchor, 1).map((d) => d.format("YYYY-MM-DD"))).toEqual([
      "2026-11-23", "2026-11-24", "2026-11-25", "2026-11-26", "2026-11-27", "2026-11-28", "2026-11-29",
    ]);
    expect(visibleDays("week", anchor, 0)[0]!.format("YYYY-MM-DD")).toBe("2026-11-22");
    const month = visibleDays("month", anchor, 1);
    expect(month).toHaveLength(42);
    expect(month[0]!.format("YYYY-MM-DD")).toBe("2026-10-26");
    expect(visibleDays("day", anchor, 1).map((d) => d.format("YYYY-MM-DD"))).toEqual(["2026-11-26"]);
    // Schedule: the seven days from the anchor, moved a week at a time.
    const agenda = visibleDays("agenda", anchor, 1).map((d) => d.format("YYYY-MM-DD"));
    expect(agenda).toHaveLength(7);
    expect([agenda[0], agenda[6]]).toEqual(["2026-11-26", "2026-12-02"]);
    expect(step("agenda", anchor, 1).format("YYYY-MM-DD")).toBe("2026-12-03");
    expect(step("month", anchor, -1).format("YYYY-MM")).toBe("2026-10");
  });

  it("counts the dates an event covers in the reader's zone", () => {
    expect(eventDates({ start: "2026-11-26T02:00:00Z", end: "2026-11-26T03:00:00Z", allDay: false }, tz)).toEqual(["2026-11-26"]);
    // 23:00–01:00 local crosses midnight; an end exactly at midnight does not.
    expect(eventDates({ start: "2026-11-26T16:00:00Z", end: "2026-11-26T18:00:00Z", allDay: false }, tz)).toEqual(["2026-11-26", "2026-11-27"]);
    expect(eventDates({ start: "2026-11-26T15:00:00Z", end: "2026-11-26T17:00:00Z", allDay: false }, tz)).toEqual(["2026-11-26"]);
    // All-day: dates, end exclusive, no zone shift even far west.
    expect(eventDates({ start: "2026-12-24T00:00:00Z", end: "2026-12-26T00:00:00Z", allDay: true }, "America/Los_Angeles")).toEqual(["2026-12-24", "2026-12-25"]);
  });

  it("puts overlapping events side by side and lets separate ones use the full width", () => {
    const day = dayjs.tz("2026-11-26", tz);
    const ev = (id: string, s: string, e: string) => ({ id, start: dayjs.tz(`2026-11-26 ${s}`, tz).toISOString(), end: dayjs.tz(`2026-11-26 ${e}`, tz).toISOString(), allDay: false });
    const placed = layoutDay([ev("a", "09:00", "10:00"), ev("b", "09:30", "11:00"), ev("c", "10:00", "10:30"), ev("d", "13:00", "14:00")], day, tz);
    const by = Object.fromEntries(placed.map((p) => [p.item.id, p]));
    expect(by.a).toMatchObject({ top: 540, height: 60, column: 0, columns: 2 });
    expect(by.b).toMatchObject({ column: 1, columns: 2 });
    expect(by.c).toMatchObject({ column: 0, columns: 2 }); // a ended: its column is free again
    expect(by.d).toMatchObject({ column: 0, columns: 1 });
  });

  it("clips events that run past midnight and gives short ones a minimum height", () => {
    const day = dayjs.tz("2026-11-26", tz);
    const late = { start: dayjs.tz("2026-11-26 23:00", tz).toISOString(), end: dayjs.tz("2026-11-27 01:00", tz).toISOString(), allDay: false };
    const short = { start: dayjs.tz("2026-11-26 08:00", tz).toISOString(), end: dayjs.tz("2026-11-26 08:05", tz).toISOString(), allDay: false };
    const [a, b] = layoutDay([late, short], day, tz).sort((x, y) => x.top - y.top);
    expect(a).toMatchObject({ top: 480, height: 15 });
    expect(b).toMatchObject({ top: 1380, height: 60 });
  });

  it("maps repeat choices to rules and back", () => {
    expect(ruleFor("weekdays", null)).toBe("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR");
    expect(ruleFor("none", "FREQ=DAILY")).toBeNull();
    expect(ruleFor("custom", "FREQ=MONTHLY;BYDAY=1FR")).toBe("FREQ=MONTHLY;BYDAY=1FR");
    expect(repeatKind("freq=weekly")).toBe("weekly");
    expect(repeatKind("FREQ=MONTHLY;BYDAY=1FR")).toBe("custom");
    expect(repeatKind(null)).toBe("none");
  });
});

describe("work week and reminders", () => {
  it("shows Monday to Friday and steps a week", () => {
    const anchor = dayjs.tz("2026-11-26 10:00", tz);
    expect(visibleDays("workweek", anchor, 0).map((d) => d.format("ddd"))).toEqual(["Mon", "Tue", "Wed", "Thu", "Fri"]);
    expect(step("workweek", anchor, 1).format("YYYY-MM-DD")).toBe("2026-12-03");
  });

  it("picks reminders whose time has come, once, while the event is not over", () => {
    const now = Date.parse("2026-11-26T02:50:00Z");
    const ev = (id: string, start: string, end: string, reminderMinutes: number | null, status = "CONFIRMED") =>
      ({ id, start, end, allDay: false, reminderMinutes, status });
    const events = [
      ev("soon", "2026-11-26T03:00:00Z", "2026-11-26T03:30:00Z", 15), // due 02:45
      ev("later", "2026-11-26T04:00:00Z", "2026-11-26T04:30:00Z", 15), // due 03:45
      ev("none", "2026-11-26T03:00:00Z", "2026-11-26T03:30:00Z", null),
      ev("over", "2026-11-26T01:00:00Z", "2026-11-26T02:00:00Z", 10),
      ev("running", "2026-11-26T02:30:00Z", "2026-11-26T03:30:00Z", 0),
      ev("cancelled", "2026-11-26T03:00:00Z", "2026-11-26T03:30:00Z", 15, "CANCELLED"),
    ];
    expect(dueReminders(events, now, new Set()).map((r) => r.event.id)).toEqual(["running", "soon"]);
    expect(dueReminders(events, now, new Set([reminderKey(events[0]!)])).map((r) => r.event.id)).toEqual(["running"]);
  });
});

describe("reminders of all-day events", () => {
  it("count from midnight of the user's own day (BUG-609)", () => {
    // Kept at midnight UTC: 07:00 in Vietnam, and the evening before in California.
    const e = { id: "d", start: "2026-12-24T00:00:00Z", end: "2026-12-25T00:00:00Z", allDay: true, reminderMinutes: 60 };
    const due = (iso: string, zone: string) => dueReminders([e], Date.parse(iso), new Set(), zone).length;
    expect(due("2026-12-23T15:59:00Z", tz)).toBe(0); // 22:59 on the 23rd
    expect(due("2026-12-23T16:01:00Z", tz)).toBe(1); // 23:01
    expect(due("2026-12-24T17:01:00Z", tz)).toBe(0); // the day is over
    expect(due("2026-12-24T06:59:00Z", "America/Los_Angeles")).toBe(0);
    expect(due("2026-12-24T07:01:00Z", "America/Los_Angeles")).toBe(1);
  });
});

describe("scheduling assistant", () => {
  it("tells free, busy and unknown guests for the chosen time", async () => {
    const { availability } = await import("./calendarView");
    const fb = { address: "a@x.test", known: true, busy: [{ start: "2027-01-12T09:00:00Z", end: "2027-01-12T11:00:00Z" }] };
    expect(availability(fb, "2027-01-12T10:30:00Z", "2027-01-12T11:30:00Z")).toBe("busy");
    expect(availability(fb, "2027-01-12T11:00:00Z", "2027-01-12T12:00:00Z")).toBe("free");
    expect(availability({ ...fb, known: false }, "2027-01-12T10:00:00Z", "2027-01-12T10:30:00Z")).toBe("unknown");
    expect(availability(undefined, "2027-01-12T10:00:00Z", "2027-01-12T10:30:00Z")).toBe("unknown");
  });
});

describe("show as and private", () => {
  it("style tentative, out of office and free time like Outlook", async () => {
    const { showAsClass } = await import("./calendarView");
    expect(showAsClass({ showAs: "BUSY", myResponse: null })).toBe("");
    expect(showAsClass({ showAs: "BUSY", myResponse: "TENTATIVE" })).toBe(" bm-cal-tentative");
    expect(showAsClass({ showAs: "BUSY", myResponse: "NEEDS-ACTION" })).toBe(" bm-cal-tentative");
    expect(showAsClass({ showAs: "TENTATIVE", myResponse: "ACCEPTED" })).toBe(" bm-cal-tentative");
    expect(showAsClass({ showAs: "OOF", myResponse: null })).toBe(" bm-cal-ev-oof");
    expect(showAsClass({ showAs: "FREE", myResponse: null })).toBe(" bm-cal-ev-free");
  });

  it("name someone else's private event", async () => {
    const { eventTitle } = await import("./calendarView");
    expect(eventTitle({ summary: "", private: true }, "Private appointment")).toBe("Private appointment");
    expect(eventTitle({ summary: "Doctor", private: true }, "Private appointment")).toBe("Doctor");
  });
});

describe("calendar options", () => {
  it("the work week follows the chosen work days", async () => {
    const { visibleDays } = await import("./calendarView");
    const days = visibleDays("workweek", dayjs("2027-01-14"), 1, [1, 2, 3, 4, 6]).map((d) => d.day());
    expect(days).toEqual([1, 2, 3, 4, 6]);
  });

  it("label the hours of a second time zone, half hours included", async () => {
    const { secondZoneLabels } = await import("./calendarView");
    const paris = secondZoneLabels("2027-01-14", "Asia/Ho_Chi_Minh", "Europe/Paris", "en-GB", "h23");
    expect(paris[9]).toBe("3:00");
    const india = secondZoneLabels("2027-01-14", "Asia/Ho_Chi_Minh", "Asia/Kolkata", "en-GB", "h23");
    expect(india[9]).toBe("7:30");
    expect(paris).toHaveLength(24);
  });
});

describe("appointment recurrence dialog", () => {
  it("reads and writes the RRULE parts it shows", () => {
    expect(rruleToRepeat("FREQ=WEEKLY;INTERVAL=2;BYDAY=FR,MO;UNTIL=20261218T235959Z")).toEqual({ unit: "WEEKLY", interval: 2, days: [5, 1], until: "2026-12-18", count: null, nth: null });
    expect(repeatToRrule({ unit: "WEEKLY", interval: 2, days: [5, 1], until: "2026-12-18" })).toBe("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,FR;UNTIL=20261218T235959Z");
    expect(repeatToRrule(rruleToRepeat("FREQ=MONTHLY;BYDAY=-1FR;COUNT=6")!)).toBe("FREQ=MONTHLY;BYDAY=-1FR;COUNT=6");
    expect(repeatToRrule({ unit: "DAILY", interval: 1, days: [], until: null })).toBe("FREQ=DAILY");
  });

  it("ends a series with the last day of the calendar's own time zone (BUG-606)", () => {
    // The end of the day in UTC is 07:00 of the next day in Vietnam (a breakfast meeting came once more) and the afternoon of the
    // last day in California (its evening class was missing).
    for (const [zone, until] of [["Asia/Ho_Chi_Minh", "20261218T165959Z"], ["America/Los_Angeles", "20261219T075959Z"], ["UTC", "20261218T235959Z"]] as const) {
      const rule = repeatToRrule({ unit: "DAILY", interval: 1, days: [], until: "2026-12-18" }, zone);
      expect(rule).toBe("FREQ=DAILY;UNTIL=" + until);
      expect(rruleToRepeat(rule, zone)?.until).toBe("2026-12-18");
    }
    expect(rruleToRepeat("FREQ=DAILY;UNTIL=20261218T235959Z", "Asia/Ho_Chi_Minh")?.until).toBe("2026-12-18"); // written before
    expect(rruleToRepeat("FREQ=DAILY;UNTIL=20261218", "America/Los_Angeles")?.until).toBe("2026-12-18");
  });

  it("ends on the day of the last time, seen from another zone than the event's own", () => {
    const until = (at: string, zone: string, rule = "FREQ=DAILY;UNTIL=20270116T045959Z") => rruleToRepeat(rule, "Asia/Ho_Chi_Minh", { at, zone })?.until;
    expect(until("2027-01-12T15:00:00Z", "America/New_York"), "10:00 there, 22:00 here").toBe("2027-01-15");
    expect(until("2027-01-13T01:00:00Z", "America/New_York"), "20:00 there, 08:00 the next day here").toBe("2027-01-16");
    expect(until("2027-01-12T15:00:00Z", "America/New_York", "FREQ=DAILY;UNTIL=20270115T140000Z"), "before that day's own").toBe("2027-01-14");
    expect(until("2027-01-12T15:00:00Z", "Eastern Standard Time"), "a zone the browser does not know").toBe("2027-01-16");
  });

  it("leaves rules it cannot show to stay as they are", () => {
    for (const r of ["FREQ=MONTHLY;BYMONTHDAY=15", "FREQ=YEARLY;BYMONTH=3", "FREQ=MONTHLY;BYDAY=1MO,3MO", "FREQ=HOURLY", "FREQ=WEEKLY;BYSETPOS=1"]) {
      expect(rruleToRepeat(r)).toBeNull();
    }
  });
});

describe("week numbers", () => {
  it("follow ISO 8601", () => {
    expect(isoWeek(dayjs("2026-11-30"))).toBe(49);
    expect(isoWeek(dayjs("2027-01-01"))).toBe(53); // Friday: last week of 2026
    expect(isoWeek(dayjs("2027-01-04"))).toBe(1);
    expect(isoWeek(dayjs("2024-12-30"))).toBe(1); // Monday of 2025's week 1
    expect(isoWeek(dayjs("2021-01-03"))).toBe(53);
  });
});

describe("conditional formatting", () => {
  const e = { summary: "Họp KHÁCH HÀNG quý", location: "Phòng 3", organizerName: "Lê Văn Giám", organizerEmail: "giamdoc@bluemail.test" };
  it("takes the first enabled rule whose field contains the text, ignoring case", () => {
    expect(formatColor(e, [
      { field: "SUBJECT", contains: "nội bộ", color: "green", enabled: true },
      { field: "SUBJECT", contains: "khách hàng", color: "red", enabled: false },
      { field: "ORGANIZER", contains: "GIAMDOC@", color: "purple", enabled: true },
      { field: "SUBJECT", contains: "khách hàng", color: "red", enabled: true },
    ])).toBe("purple");
    expect(formatColor(e, [{ field: "LOCATION", contains: "phòng 3", color: "teal", enabled: true }])).toBe("teal");
    expect(formatColor({ ...e, location: null }, [{ field: "LOCATION", contains: "phòng", color: "teal", enabled: true }])).toBeNull();
    expect(formatColor(e, [{ field: "SUBJECT", contains: "  ", color: "red", enabled: true }])).toBeNull();
    // Vietnamese written decomposed (NFD) still matches.
    expect(formatColor({ ...e, summary: "Khách hàng".normalize("NFD") }, [{ field: "SUBJECT", contains: "khách", color: "red", enabled: true }])).toBe("red");
  });
});

describe("declined meetings", () => {
  it("never remind and are shown struck through", () => {
    const now = Date.parse("2026-11-30T09:00:00Z");
    const e = { id: "a", start: "2026-11-30T09:05:00Z", end: "2026-11-30T10:00:00Z", allDay: false, reminderMinutes: 10, myResponse: "DECLINED" };
    expect(dueReminders([e], now, new Set())).toEqual([]);
    expect(dueReminders([{ ...e, myResponse: "ACCEPTED" }], now, new Set())).toHaveLength(1);
    expect(showAsClass({ showAs: "BUSY", myResponse: "DECLINED" })).toBe(" bm-cal-declined");
  });
});
