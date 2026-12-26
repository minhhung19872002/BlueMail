import type { Dayjs } from "dayjs";
import type { CalendarEvent } from "./calendarApi";
import { addDays } from "./calendarView";

// "E-mail Calendar" message parts (a message body, so plain inline styles, not theme tokens).

export type Range = "today" | "tomorrow" | "next7" | "next30";
export type Detail = "BUSY" | "FULL";

export const escapeHtml = (s: string) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");

/** First day and the day after the last one of a range, from today in the user's zone. */
export function rangeDays(range: Range, today: Dayjs): [Dayjs, Dayjs] {
  const start = today.startOf("day");
  switch (range) {
    case "today": return [start, addDays(start, 1)];
    case "tomorrow": return [addDays(start, 1), addDays(start, 2)];
    case "next7": return [start, addDays(start, 7)];
    default: return [start, addDays(start, 30)];
  }
}

/**
 * The message body of "E-mail Calendar": one table row per event (busy blocks only, or with title and place),
 * grouped by day; every value is escaped text. The same events as the attached file: a private one shows its time only,
 * birthdays, holidays and refused meetings are left out, and free time is not called busy (BUG-608).
 */
export function calendarHtml(events: CalendarEvent[], detail: Detail, labels: { day: (iso: string, allDay: boolean) => string; time: (iso: string) => string; allDay: string; busy: string; nothing: string }): string {
  events = events.filter((e) => (e.kind ?? "EVENT") === "EVENT" && e.myResponse !== "DECLINED"
    && (detail === "FULL" || (e.showAs !== "FREE" && e.showAs !== "WORKINGELSEWHERE")));
  if (events.length === 0) return `<p>${escapeHtml(labels.nothing)}</p>`;
  const rows: string[] = [];
  let lastDay = "";
  for (const e of events) {
    const day = labels.day(e.start, e.allDay);
    if (day !== lastDay) {
      rows.push(`<tr><th colspan="2" style="text-align:start;padding:8px 4px 4px;border-bottom:1px solid #ccc">${escapeHtml(day)}</th></tr>`);
      lastDay = day;
    }
    const when = e.allDay ? labels.allDay : `${labels.time(e.start)} – ${labels.time(e.end)}`;
    const what = detail === "FULL" && !e.private ? escapeHtml(e.summary) + (e.location ? ` <span style="color:#666">(${escapeHtml(e.location)})</span>` : "") : escapeHtml(labels.busy);
    rows.push(`<tr><td style="padding:2px 12px 2px 4px;white-space:nowrap">${escapeHtml(when)}</td><td style="padding:2px 4px">${what}</td></tr>`);
  }
  return `<table style="border-collapse:collapse">${rows.join("")}</table>`;
}
