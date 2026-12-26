// Every value shown to the user is formatted with the user's locale and time zone (PROMPT 0.2, 14.15).

export interface UserFormat {
  locale: string;
  timeZone: string;
  hourCycle: "h12" | "h23" | null;
}

/** Gmail-style list time: today -> time, this year -> day + month, older -> full date. */
export function listTime(iso: string, f: UserFormat, now: Date = new Date()): string {
  const d = new Date(iso);
  const zoned = (x: Date) =>
    new Intl.DateTimeFormat("en-CA", { timeZone: f.timeZone, year: "numeric", month: "2-digit", day: "2-digit" }).format(x);
  const opts: Intl.DateTimeFormatOptions = { timeZone: f.timeZone };
  if (zoned(d) === zoned(now)) {
    return new Intl.DateTimeFormat(f.locale, { ...opts, timeStyle: "short", hourCycle: f.hourCycle ?? undefined }).format(d);
  }
  const sameYear = zoned(d).slice(0, 4) === zoned(now).slice(0, 4);
  return new Intl.DateTimeFormat(f.locale, sameYear ? { ...opts, day: "numeric", month: "short" } : { ...opts, dateStyle: "short" }).format(d);
}

export function dateTime(iso: string, f: UserFormat): string {
  return new Intl.DateTimeFormat(f.locale, {
    timeZone: f.timeZone,
    dateStyle: "medium",
    timeStyle: "short",
    hourCycle: f.hourCycle ?? undefined,
  }).format(new Date(iso));
}

export function date(iso: string, f: UserFormat): string {
  return new Intl.DateTimeFormat(f.locale, { timeZone: f.timeZone, dateStyle: "medium" }).format(new Date(iso));
}

/** 1,234.5 / 1.234,5 in the person's language, not the browser's. */
export const number = (n: number, locale: string, digits = 0): string => new Intl.NumberFormat(locale, { maximumFractionDigits: digits }).format(n);

/** For fields that take fractions: without it "7,5" typed in Vietnamese was read as 75. */
export const decimalSeparator = (locale: string): string => new Intl.NumberFormat(locale).formatToParts(1.5).find((p) => p.type === "decimal")!.value;

const units = ["byte", "kilobyte", "megabyte", "gigabyte", "terabyte"] as const;

/** 3.2 GB / 3,2 GB depending on locale. */
export function bytes(n: number, locale: string): string {
  let i = 0;
  let v = n;
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  return new Intl.NumberFormat(locale, {
    style: "unit",
    unit: units[i],
    unitDisplay: "short",
    maximumFractionDigits: v < 10 && i > 0 ? 1 : 0,
  }).format(v);
}
