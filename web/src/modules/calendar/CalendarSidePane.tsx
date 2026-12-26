import { useEffect, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import { Button, Checkbox } from "antd";
import { LeftOutlined, RightOutlined } from "@ant-design/icons";
import { useTranslation } from "react-i18next";
import dayjs, { type Dayjs } from "dayjs";
import { useUserFormat } from "../../session";
import { addDays, step, visibleDays } from "./calendarView";

/** Outlook's small month beside the calendar: the days in view are marked, a click goes to that day. */
export function MiniMonth({ anchor, inView, weekStart, tz, onDay }: { anchor: Dayjs; inView: Dayjs[]; weekStart: number; tz: string; onDay: (d: Dayjs) => void }) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const [month, setMonth] = useState(() => anchor.startOf("month"));
  const chosen = anchor.format("YYYY-MM-DD");
  useEffect(() => setMonth(anchor.startOf("month")), [chosen]); // eslint-disable-line react-hooks/exhaustive-deps
  const grid = useRef<HTMLDivElement>(null);
  const moved = useRef(false);
  useEffect(() => {
    if (!moved.current) return;
    moved.current = false;
    grid.current?.querySelector<HTMLElement>(`[data-day="${chosen}"]`)?.focus();
  });

  const days = visibleDays("month", month, weekStart);
  const today = dayjs().tz(tz).format("YYYY-MM-DD");
  const shown = new Set(inView.map((d) => d.format("YYYY-MM-DD")));
  // One day takes the Tab key, the arrows go on from it: not 42 stops on the way to the calendar.
  const stop = days.some((d) => d.format("YYYY-MM-DD") === chosen) ? chosen : month.format("YYYY-MM-DD");
  const weekday = new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", weekday: "narrow" });
  const full = new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", dateStyle: "full" });
  const title = new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", month: "long", year: "numeric" });
  const onKey = (e: KeyboardEvent<HTMLElement>) => {
    const forward = getComputedStyle(e.currentTarget).direction === "rtl" ? -1 : 1;
    const by = { ArrowLeft: -forward, ArrowRight: forward, ArrowUp: -7, ArrowDown: 7 }[e.key];
    const from = (e.target as HTMLElement).dataset.day;
    if (!by || !from) return;
    e.preventDefault();
    moved.current = true;
    onDay(addDays(dayjs.tz(from, tz), by));
  };
  return (
    <div className="bm-mini" role="group" aria-label={t("calendar.miniMonth")}>
      <div className="bm-mini-head">
        <span className="bm-mini-title" aria-live="polite">{title.format(new Date(month.format("YYYY-MM-DD") + "T12:00:00Z"))}</span>
        <Button size="small" type="text" icon={<LeftOutlined className="bm-flip-rtl" />} aria-label={t("calendar.previousMonth")} onClick={() => setMonth((m) => step("month", m, -1))} />
        <Button size="small" type="text" icon={<RightOutlined className="bm-flip-rtl" />} aria-label={t("calendar.nextMonth")} onClick={() => setMonth((m) => step("month", m, 1))} />
      </div>
      <div className="bm-mini-grid" ref={grid} onKeyDown={onKey}>
        {days.slice(0, 7).map((d) => <span key={d.day()} className="bm-mini-weekday" aria-hidden>{weekday.format(new Date(Date.UTC(2026, 10, 1 + d.day())))}</span>)}
        {days.map((d) => {
          const key = d.format("YYYY-MM-DD");
          const cls = ["bm-mini-day", shown.has(key) && "bm-mini-shown", d.month() !== month.month() && "bm-mini-other", key === today && "bm-mini-today"].filter(Boolean).join(" ");
          return (
            <button key={key} type="button" className={cls} data-day={key} tabIndex={key === stop ? 0 : -1} aria-current={key === today ? "date" : undefined}
              aria-pressed={shown.has(key)} aria-label={full.format(new Date(key + "T12:00:00Z"))} onClick={() => onDay(d)}>{d.date()}</button>
          );
        })}
      </div>
    </div>
  );
}

export interface CalendarEntry { id: string; name: string; color: string }

/** Outlook's list of calendars: one's own and those shared by others, each shown or hidden by its box. */
export function CalendarList({ title, entries, shown, onChange, extra }: {
  title: string; entries: CalendarEntry[]; shown: string[]; onChange: (shown: string[]) => void; extra?: ReactNode;
}) {
  return (
    <div className="bm-cal-list" role="group" aria-label={title}>
      <h3 className="bm-cal-list-head">{title}</h3>
      {entries.map((c) => (
        <Checkbox key={c.id} checked={shown.includes(c.id)} style={{ ["--bm-cal-color" as string]: c.color }} className="bm-cal-list-item"
          onChange={(e) => onChange(e.target.checked ? [...shown, c.id] : shown.filter((x) => x !== c.id))}><span dir="auto">{c.name}</span></Checkbox>
      ))}
      {extra}
    </div>
  );
}
