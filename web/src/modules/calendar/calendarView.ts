import dayjs, { type Dayjs } from "dayjs";
import utc from "dayjs/plugin/utc";
import timezone from "dayjs/plugin/timezone";
import type { RepeatRule, RepeatUnit } from "../tasks/tasksApi";

dayjs.extend(utc);
dayjs.extend(timezone);

export type CalendarView = "day" | "workweek" | "week" | "month" | "agenda";

/** Outlook "Schedule" view: the next days as one list. */
export const AgendaDays = 7;

/**
 * Midnight `n` days after (or before) a midnight. dayjs keeps the old offset when it adds days: once the clock had changed in between,
 * the new day began an hour early or late.
 */
export const addDays = (midnight: Dayjs, n: number): Dayjs => midnight.add(n, "day").startOf("day");

/** The days a view shows around `anchor` (in the user's zone); weeks start on `weekStart` (0 = Sunday, 1 = Monday). */
export function visibleDays(view: CalendarView, anchor: Dayjs, weekStart: number, workDays: number[] = [1, 2, 3, 4, 5]): Dayjs[] {
  const day = anchor.startOf("day");
  if (view === "day") return [day];
  if (view === "agenda") return Array.from({ length: AgendaDays }, (_, i) => addDays(day, i));
  if (view === "week" || view === "workweek") {
    const first = addDays(day, -((day.day() - weekStart + 7) % 7));
    const week = Array.from({ length: 7 }, (_, i) => addDays(first, i));
    // Outlook's "Work week": the work days chosen in the calendar options (Monday to Friday by default).
    return view === "workweek" ? week.filter((d) => workDays.includes(d.day())) : week;
  }
  const month = day.startOf("month");
  const first = addDays(month, -((month.day() - weekStart + 7) % 7));
  return Array.from({ length: 42 }, (_, i) => addDays(first, i));
}

/** Moves the anchor one view forward (+1) or back (-1). */
export function step(view: CalendarView, anchor: Dayjs, direction: 1 | -1): Dayjs {
  if (view === "agenda") return addDays(anchor, direction * AgendaDays);
  return anchor.add(direction, view === "workweek" ? "week" : view).startOf("day");
}

export interface Span {
  start: string;
  end: string;
  allDay: boolean;
}

/**
 * The calendar dates an event covers, as YYYY-MM-DD in the user's zone. All-day events are dates (UTC midnight,
 * end exclusive); timed ones count every day they touch, an end exactly at midnight not counting the next day.
 */
export function eventDates(e: Span, tz: string): string[] {
  const s = e.allDay ? dayjs.utc(e.start) : dayjs(e.start).tz(tz);
  const endRaw = e.allDay ? dayjs.utc(e.end) : dayjs(e.end).tz(tz);
  const last = endRaw.subtract(1, "millisecond").isBefore(s) ? s : endRaw.subtract(1, "millisecond");
  const out: string[] = [];
  for (let d = s.startOf("day"); !d.isAfter(last, "day") && out.length < 400; d = d.add(1, "day")) out.push(d.format("YYYY-MM-DD"));
  return out;
}

export interface Placed<T> {
  item: T;
  /** Where the hours of the clock put it (10:00 is 600, also on a day the clock changes), clipped to the day. */
  top: number;
  height: number;
  column: number;
  columns: number;
}

/**
 * Timed events of one day placed in a time grid: overlapping events share the width (each cluster of overlapping
 * events gets as many columns as it needs, every event takes the first free one).
 */
export function layoutDay<T extends Span>(events: T[], day: Dayjs, tz: string): Placed<T>[] {
  const dayStart = day.tz(tz, true).startOf("day");
  const dayEnd = addDays(dayStart, 1);
  const minute = (t: Dayjs) => { const w = t.tz(tz); return w.hour() * 60 + w.minute() + w.second() / 60; };
  const timed = events
    .filter((e) => !e.allDay)
    .map((e) => ({ e, s: dayjs(e.start), f: dayjs(e.end) }))
    .filter((x) => x.s.isBefore(dayEnd) && x.f.isAfter(dayStart))
    .sort((a, b) => a.s.valueOf() - b.s.valueOf() || b.f.valueOf() - a.f.valueOf());

  const placed: Placed<T>[] = [];
  let cluster: { p: Placed<T>; end: number }[] = [];
  let clusterEnd = -Infinity;
  const flush = () => {
    const n = Math.max(1, ...cluster.map((c) => c.p.column + 1));
    for (const c of cluster) c.p.columns = n;
    cluster = [];
  };
  for (const x of timed) {
    const s = x.s.isBefore(dayStart) ? 0 : minute(x.s);
    const f = x.f.isBefore(dayEnd) ? Math.max(minute(x.f), s + 15) : 1440;
    if (s >= clusterEnd) {
      flush();
      clusterEnd = -Infinity;
    }
    const used = new Set(cluster.filter((c) => c.end > s).map((c) => c.p.column));
    let column = 0;
    while (used.has(column)) column++;
    const p: Placed<T> = { item: x.e, top: s, height: Math.max(15, f - s), column, columns: 1 };
    placed.push(p);
    cluster.push({ p, end: f });
    clusterEnd = Math.max(clusterEnd, f);
  }
  flush();
  return placed;
}

export type RepeatKind = "none" | "daily" | "weekdays" | "weekly" | "monthly" | "yearly" | "custom";

const rules: Record<Exclude<RepeatKind, "none" | "custom">, string> = {
  daily: "FREQ=DAILY",
  weekdays: "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR",
  weekly: "FREQ=WEEKLY",
  monthly: "FREQ=MONTHLY",
  yearly: "FREQ=YEARLY",
};

/** RRULE for a repeat choice of the editor. */
export function ruleFor(kind: RepeatKind, keep: string | null): string | null {
  if (kind === "none") return null;
  if (kind === "custom") return keep;
  return rules[kind];
}

/** The editor choice for a stored rule ("custom" when it is something else, e.g. from another calendar). */
export function repeatKind(rule: string | null): RepeatKind {
  if (!rule) return "none";
  const found = (Object.keys(rules) as (keyof typeof rules)[]).find((k) => rules[k] === rule.toUpperCase());
  return found ?? "custom";
}

const rruleDays = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

/**
 * An event RRULE (RFC 5545) as the recurrence dialog edits it, or null when it uses parts the dialog does not show
 * (BYMONTHDAY, BYMONTH, several ordinal days...): those rules are kept as they are.
 * The last day is that of the calendar's time zone ("UTC" for all-day events); `first` is one time of the series, in the event's own zone.
 */
export function rruleToRepeat(rule: string | null, zone = "UTC", first?: SeriesTime): RepeatRule | null {
  if (!rule) return null;
  const r: RepeatRule = { unit: "DAILY", interval: 1, days: [], until: null, count: null, nth: null };
  let freq = "";
  for (const part of rule.toUpperCase().split(";").filter(Boolean)) {
    const [key = "", value = ""] = part.split("=");
    if (key === "FREQ" && ["DAILY", "WEEKLY", "MONTHLY", "YEARLY"].includes(value)) freq = value;
    else if (key === "INTERVAL" && /^\d{1,2}$/.test(value) && Number(value) >= 1) r.interval = Number(value);
    else if (key === "COUNT" && /^\d{1,3}$/.test(value) && Number(value) >= 1) r.count = Number(value);
    else if (key === "UNTIL" && /^\d{8}/.test(value)) r.until = lastDay(value, zone, first);
    else if (key === "BYDAY") {
      const items = value.split(",").map((v) => /^(-1|[1-4])?(SU|MO|TU|WE|TH|FR|SA)$/.exec(v));
      if (items.some((m) => !m)) return null;
      const ordinals = items.filter((m) => m![1]);
      if (ordinals.length > 0 && items.length > 1) return null;
      if (ordinals.length === 1) r.nth = Number(items[0]![1]);
      r.days = items.map((m) => rruleDays.indexOf(m![2]!));
    } else if (key !== "WKST") return null;
  }
  if (!freq || (r.nth && freq !== "MONTHLY") || (!r.nth && r.days.length > 0 && freq !== "WEEKLY")) return null;
  r.unit = freq as RepeatUnit;
  return r;
}

/** A time of the series and the zone the event was made in, which its times follow. */
export interface SeriesTime { at: string; zone: string }

/**
 * The day an UNTIL names; "T235959Z" is that day whatever the zone, as it was written before BUG-606. The end of a day in the event's
 * zone can be the next day here although the last meeting is not: with `first`, it is the day of the last time the series can have.
 */
function lastDay(until: string, zone: string, first?: SeriesTime): string {
  const day = `${until.slice(0, 4)}-${until.slice(4, 6)}-${until.slice(6, 8)}`;
  const time = /^T(\d{2})(\d{2})(\d{2})Z$/.exec(until.slice(8));
  if (!time || time[0] === "T235959Z") return day;
  const end = dayjs.utc(`${day}T${time[1]}:${time[2]}:${time[3]}Z`);
  return (first && lastTime(end, first) || end).tz(zone).format("YYYY-MM-DD");
}

function lastTime(end: Dayjs, first: SeriesTime): Dayjs | null {
  try {
    const there = end.tz(first.zone);
    const on = (d: Dayjs) => dayjs.tz(`${d.format("YYYY-MM-DD")}T${dayjs.utc(first.at).tz(first.zone).format("HH:mm:ss")}`, first.zone);
    const last = on(there);
    return last.isAfter(end) ? on(there.subtract(1, "day")) : last;
  } catch {
    return null; // a zone the browser does not know, from an imported event
  }
}

const endOf = (day: string, zone: string) => dayjs.tz(`${day}T23:59:59`, zone).utc().format("YYYYMMDD[T]HHmmss[Z]");

/** The rule with the same last day in another zone: an event that becomes an all-day one, or the other way round. */
export const untilInZone = (rule: string, from: string, to: string, first?: SeriesTime): string =>
  rule.replace(/UNTIL=(\d{8}[^;]*)/i, (_, until: string) => `UNTIL=${endOf(lastDay(until.toUpperCase(), from, first), to)}`);

/**
 * Whether the rule ends before its first time on or after `start` (YYYY-MM-DD): the server lists no time of such a series at all,
 * so the event could not be seen or deleted any more.
 */
export function endsBeforeItBegins(r: RepeatRule, start: string, weekStart = 1): boolean {
  if (!r.until) return false;
  if (r.until < start) return true;
  const first = dayjs.utc(start);
  if (r.unit === "WEEKLY" && r.days.length > 0) {
    const inWeek = (first.day() - weekStart + 7) % 7;
    for (let i = 0; i < 7 * (r.interval + 1); i++) {
      const d = first.add(i, "day");
      if (Math.floor((i + inWeek) / 7) % r.interval === 0 && r.days.includes(d.day())) return r.until < d.format("YYYY-MM-DD");
    }
  }
  if (r.unit === "MONTHLY" && r.nth) {
    for (let m = 0; m <= 1; m++) {
      const month = first.startOf("month").add(m * r.interval, "month");
      const days = Array.from({ length: month.daysInMonth() }, (_, i) => month.add(i, "day")).filter((d) => d.day() === r.days[0]);
      const d = r.nth < 0 ? days[days.length - 1] : days[r.nth - 1];
      if (d && !d.isBefore(first)) return r.until < d.format("YYYY-MM-DD");
    }
  }
  return false;
}

/**
 * The RRULE for a dialog rule; UNTIL is the end of that day in the calendar's time zone ("UTC" for all-day events), written in UTC.
 * "Every 2 weeks on Sunday and Monday" needs to say where a week begins, as Outlook does: the standard's own is Monday.
 */
export function repeatToRrule(r: RepeatRule, zone = "UTC", weekStart = 1): string {
  const days = r.unit === "WEEKLY" ? [...new Set(r.days)].sort((a, b) => ((a + 6) % 7) - ((b + 6) % 7)) : [];
  return [
    `FREQ=${r.unit}`,
    ...(r.interval > 1 ? [`INTERVAL=${r.interval}`] : []),
    ...(days.length > 0 ? [`BYDAY=${days.map((d) => rruleDays[d]).join(",")}`] : []),
    ...(r.unit === "MONTHLY" && r.nth && r.days.length === 1 ? [`BYDAY=${r.nth}${rruleDays[r.days[0]!]}`] : []),
    ...(r.until ? [`UNTIL=${endOf(r.until, zone)}`] : r.count ? [`COUNT=${r.count}`] : []),
    ...(days.length > 0 && r.interval > 1 && weekStart !== 1 ? [`WKST=${rruleDays[weekStart]}`] : []),
  ].join(";");
}

/** ISO 8601 week number (weeks start on Monday; week 1 holds the year's first Thursday). */
export function isoWeek(d: Dayjs): number {
  const date = new Date(Date.UTC(d.year(), d.month(), d.date()));
  const day = (date.getUTCDay() + 6) % 7;
  date.setUTCDate(date.getUTCDate() - day + 3); // the Thursday of this week
  const firstThursday = new Date(Date.UTC(date.getUTCFullYear(), 0, 4));
  return 1 + Math.round(((date.getTime() - firstThursday.getTime()) / 86_400_000 - 3 + ((firstThursday.getUTCDay() + 6) % 7)) / 7);
}

export const eventColors: Record<string, string> = {
  blue: "#1a5fb4", green: "#26734d", red: "#a51d2d", purple: "#6b2fa0", orange: "#9c4b00", teal: "#0f6b6b", gray: "#5e5c64",
};

export interface Reminder<T> {
  event: T;
  /** When the reminder is due. */
  at: number;
}

/**
 * Reminders due now: the event has a reminder, its time (start - minutes) has come, the event has not ended, and it
 * was not shown yet (`shown` holds `id|start`). A reminder missed while the page was closed shows once, if the
 * event is still ahead or running.
 */
export function dueReminders<T extends Span & { id: string; reminderMinutes: number | null; status?: string; myResponse?: string | null }>(
  events: T[], now: number, shown: ReadonlySet<string>, tz = "UTC"): Reminder<T>[] {
  // An all-day event is a date kept at midnight UTC: it starts at the user's own midnight (BUG-609).
  const time = (e: T, iso: string) => (e.allDay ? dayjs.tz(dayjs.utc(iso).format("YYYY-MM-DDTHH:mm:ss"), tz).valueOf() : Date.parse(iso));
  return events
    // A meeting I declined (shown with "Show declined events") never reminds me.
    .filter((e) => e.reminderMinutes !== null && e.status !== "CANCELLED" && e.myResponse !== "DECLINED")
    .map((e) => ({ event: e, at: time(e, e.start) - (e.reminderMinutes ?? 0) * 60_000 }))
    .filter((r) => r.at <= now && time(r.event, r.event.end) > now && !shown.has(reminderKey(r.event)))
    .sort((a, b) => a.at - b.at);
}

export const reminderKey = (e: { id: string; start: string }) => `${e.id}|${e.start}`;

export interface FreeBusy {
  address: string;
  known: boolean;
  busy: { start: string; end: string }[];
}

/** Whether a guest is free for [start, end): "unknown" outside the organisation (their calendar is not visible). */
export function availability(fb: FreeBusy | undefined, start: string, end: string): "free" | "busy" | "unknown" {
  if (!fb || !fb.known) return "unknown";
  const s = Date.parse(start);
  const e = Date.parse(end);
  return fb.busy.some((b) => Date.parse(b.start) < e && Date.parse(b.end) > s) ? "busy" : "free";
}

/** CSS classes for Outlook "Show as" (a tentative answer looks tentative too). */
export function showAsClass(e: { showAs?: string; myResponse: string | null }): string {
  if (e.myResponse === "DECLINED") return " bm-cal-declined"; // Outlook "Show declined events": struck through
  // "NEEDS-ACTION": moved since I answered, so not sure either (BUG-733).
  if (e.myResponse === "TENTATIVE" || e.myResponse === "NEEDS-ACTION" || e.showAs === "TENTATIVE") return " bm-cal-tentative";
  if (e.showAs === "OOF") return " bm-cal-ev-oof";
  if (e.showAs === "FREE") return " bm-cal-ev-free";
  if (e.showAs === "WORKINGELSEWHERE") return " bm-cal-ev-elsewhere";
  return "";
}

/** The title to show: someone else's private event arrives without one. */
export function eventTitle(e: { summary: string; private?: boolean }, privateLabel: string): string {
  return e.summary || (e.private ? privateLabel : "");
}

/**
 * Outlook "Show a second time zone": the time in <paramref name="other"/> at each hour of <paramref name="day"/> in
 * <paramref name="zone"/> ("14:30" when the zones are half an hour apart).
 */
export function secondZoneLabels(day: string, zone: string, other: string, locale: string, hourCycle?: "h12" | "h23"): string[] {
  return Array.from({ length: 24 }, (_, h) => {
    const at = dayjs.tz(`${day}T${String(h).padStart(2, "0")}:00`, zone).toDate();
    return new Intl.DateTimeFormat(locale, { timeZone: other, hour: "numeric", minute: "2-digit", hourCycle }).format(at);
  });
}

/** A short name of a zone at a moment ("GMT+7", "CET"). */
export function zoneName(zone: string, locale: string, at = new Date()): string {
  return new Intl.DateTimeFormat(locale, { timeZone: zone, timeZoneName: "short" }).formatToParts(at).find((p) => p.type === "timeZoneName")?.value ?? zone;
}


/** What a conditional formatting rule needs of an event. */
export interface FormatTarget {
  summary: string;
  location: string | null;
  organizerName: string | null;
  organizerEmail: string | null;
}

/** A rule of Outlook's calendar "Conditional formatting" (settings `calendarFormatting`). */
export interface FormatRule {
  field: "SUBJECT" | "ORGANIZER" | "LOCATION";
  contains: string;
  color: string;
  enabled: boolean;
}

/**
 * The colour Outlook's "Conditional formatting" gives an event: the first enabled rule whose field contains the text
 * (ignoring case and accents' composition), else null (the event's own colour).
 */
export function formatColor(e: FormatTarget, rules: readonly FormatRule[]): string | null {
  const norm = (v: string | null | undefined) => (v ?? "").normalize("NFC").toLocaleLowerCase();
  for (const r of rules) {
    const text = norm(r.contains.trim());
    if (!r.enabled || text.length === 0) continue;
    const value = r.field === "SUBJECT" ? norm(e.summary)
      : r.field === "LOCATION" ? norm(e.location)
        : `${norm(e.organizerName)} ${norm(e.organizerEmail)}`;
    if (value.includes(text)) return r.color;
  }
  return null;
}
