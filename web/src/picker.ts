import dayjs, { type Dayjs } from "dayjs";
import utc from "dayjs/plugin/utc";
import timezone from "dayjs/plugin/timezone";
import updateLocale from "dayjs/plugin/updateLocale";
import customParseFormat from "dayjs/plugin/customParseFormat";
import type { UserFormat } from "./format";

dayjs.extend(utc);
dayjs.extend(timezone);
dayjs.extend(updateLocale);
dayjs.extend(customParseFormat); // before readDayHalves, which goes around its parse

/** The day the weeks of date pickers begin on (0 = Sunday): the person's own choice. antd takes it from the one dayjs locale there is. */
export const startWeekOn = (day: number): void => { dayjs.updateLocale("en", { weekStart: day }); };

type DayHalf = (hour: number, minute: number, lower: boolean) => string;
interface ParseConfig { date: unknown }

/** The words for the halves of the day when they are not AM and PM. */
let halves: [string, string] | null = null;
const meridiem: DayHalf = (hour, _, lower) => { const word = halves![hour < 12 ? 0 : 1]; return lower ? word.toLowerCase() : word; };

/** dayjs takes noon for the morning when it reads another language's words, so they are read as AM and PM. */
const readDayHalves = (_: unknown, cls: new () => Dayjs): void => {
  const proto = cls.prototype as unknown as { parse: (cfg: ParseConfig) => void };
  const parse = proto.parse;
  proto.parse = function (cfg) {
    if (!halves || typeof cfg.date !== "string") { parse.call(this, cfg); return; }
    const [am, pm] = halves.map((x) => x.toLowerCase());
    const locale = dayjs.Ls.en as { meridiem?: DayHalf };
    cfg.date = cfg.date.replace(/\p{L}+$/u, (word) => (word.toLowerCase() === am ? "AM" : word.toLowerCase() === pm ? "PM" : word));
    delete locale.meridiem;
    try {
      parse.call(this, cfg);
    } finally {
      locale.meridiem = meridiem;
    }
  };
};
dayjs.extend(readDayHalves);

/** Fields and their columns write the halves of the day as the rest of the page does: SA and CH in Vietnamese (BUG-1028). */
export function writeDayHalves(locale: string): void {
  const half = (hour: number) => new Intl.DateTimeFormat(locale, { hour: "numeric", hourCycle: "h12" }).formatToParts(new Date(2026, 0, 2, hour)).find((p) => p.type === "dayPeriod")?.value;
  const [am, pm] = [half(6), half(18)];
  halves = am && pm && am.toUpperCase() !== "AM" ? [am, pm] : null;
  const en = dayjs.Ls.en as { meridiem?: DayHalf };
  if (halves) en.meridiem = meridiem;
  else delete en.meridiem;
}

/** antd's column writes AM and PM unless it is told to ask dayjs. */
export const dayHalfCells = { cellMeridiemFormat: "A" };

// Date pickers work in the computer's zone; everything else BlueMail shows is in the zone the user chose. These turn one into the
// other, so "send at 08:00" means 08:00 as the page shows it (BUG-610).

/** An instant as the picker shows it: the user's wall time. */
export const toPicker = (at: string | Dayjs, tz: string): Dayjs => dayjs(dayjs(at).tz(tz).format("YYYY-MM-DDTHH:mm:ss"));

/** The instant a picked wall time means in the user's zone. */
export const fromPicker = (d: Dayjs, tz: string): Dayjs => dayjs.tz(d.format("YYYY-MM-DDTHH:mm"), tz);

/** The first and the last instant of a picked day in the user's zone. */
export const dayStart = (d: Dayjs, tz: string): string => dayjs.tz(d.format("YYYY-MM-DD") + "T00:00:00", tz).toISOString();
export const dayEnd = (d: Dayjs, tz: string): string => dayjs.tz(d.format("YYYY-MM-DD") + "T23:59:59.999", tz).toISOString();

/** Today's date in the user's zone, for a picker. */
export const pickerToday = (tz: string): Dayjs => toPicker(dayjs(), tz).startOf("day");

export interface PickerFormats {
  date: string[];
  dayMonth: string[];
  dateTime: string[];
  /** For the columns of hours and minutes. */
  time: string;
}

/**
 * Dates in fields as the person's language writes them, like all others on the page. The first format is the one shown; the others may
 * be typed too: without leading zeros, and the year first.
 */
export function pickerFormats(f: Pick<UserFormat, "locale" | "hourCycle">): PickerFormats {
  const written = (pads: boolean) => new Intl.DateTimeFormat(f.locale, { day: "2-digit", month: "2-digit", year: "numeric" }).formatToParts(new Date(2026, 0, 2))
    .map((p) => (p.type === "day" ? (pads ? "DD" : "D") : p.type === "month" ? (pads ? "MM" : "M") : p.type === "year" ? "YYYY" : p.value)).join("");
  const date = [written(true), written(false), "YYYY-MM-DD"];
  const cycle = f.hourCycle ?? new Intl.DateTimeFormat(f.locale, { hour: "numeric" }).resolvedOptions().hourCycle;
  const times = cycle === "h12" || cycle === "h11" ? ["h:mm A", "h:mm a", "hh:mm A", "HH:mm"] : ["HH:mm", "H:mm"];
  return {
    date, dayMonth: date.slice(0, 2).map((d) => d.replace(/[^DM]*YYYY[^DM]*/, "")), time: times[0]!,
    dateTime: date.flatMap((d) => times.map((time) => `${d} ${time}`)),
  };
}
