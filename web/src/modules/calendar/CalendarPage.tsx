import { useEffect, useMemo, useRef, useState } from "react";
import { useQueries } from "@tanstack/react-query";
import { useNavigate, useSearchParams } from "react-router-dom";
import { useSettings } from "../settings/settingsApi";
import { App, Button, Checkbox, DatePicker, Form, Grid, Input, Modal, Segmented, Select, Space, Spin, Switch, Tag, Tooltip, Typography } from "antd";
import { CalendarOutlined, ContactsOutlined, CopyOutlined, PrinterOutlined, DeleteOutlined, EditOutlined, EnvironmentOutlined, ShareAltOutlined, LeftOutlined, LockOutlined, PlusOutlined, RightOutlined, SyncOutlined, TeamOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import type { TFunction } from "i18next";
import dayjs, { type Dayjs } from "dayjs";
import { ApiError } from "../../api/client";
import { useMe, usePickerFormats, useUserFormat } from "../../session";
import { fromPicker, toPicker } from "../../picker";
import { calendarApi, calendarKeys, showAsValues, type LunarDate, type CalendarEvent, type EventInput, type SharedCalendar, type ShowAs } from "./calendarApi";
import { CalendarSharing } from "./CalendarSharing";
import { CalendarGroups } from "./CalendarGroups";
import { CalendarList, MiniMonth } from "./CalendarSidePane";
import { GuestSelect } from "./GuestSelect";
import { EmailCalendar } from "./EmailCalendar";
import { RepeatEditor, useRepeatLabel } from "../tasks/RepeatEditor";
import { formatRepeat, type RepeatRule } from "../tasks/tasksApi";
import { addDays, availability, eventColors, formatColor, eventDates, eventTitle, layoutDay, secondZoneLabels, showAsClass, zoneName, isoWeek, repeatKind, endsBeforeItBegins, repeatToRrule, ruleFor, rruleToRepeat, step, untilInZone, visibleDays, type CalendarView, type RepeatKind } from "./calendarView";
import { useOnce } from "../../useOnce";
import { fold } from "../mail/search";
import { focusField } from "../../dialogFocus";

/** Height of one row of the day/week grid; an hour is (60 / time scale) rows (Outlook "Time scale"). */
const SlotPx = 24;

/** One colour for each calendar somebody shared (Outlook), in the order they are listed; an event with a colour of its own keeps it. */
const sharedColors = ["teal", "purple", "orange", "green", "red", "gray"];
const sharedColor = (list: SharedCalendar[], userId: string): string => sharedColors[Math.max(0, list.findIndex((s) => s.userId === userId)) % sharedColors.length]!;

/** Calendar like Outlook on the web: day, week and month views, events with guests (invitations go out by mail). */
export function CalendarPage() {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const dates = usePickerFormats();
  const me = useMe();
  const tz = fmt.timeZone;
  const weekStart = me.weekStart ?? 1;
  const [view, setView] = useState<CalendarView>(() => (window.innerWidth < 768 ? "day" : "week"));
  const [anchor, setAnchor] = useState<Dayjs>(() => dayjs().tz(tz));
  const [open, setOpen] = useState<CalendarEvent | null>(null);
  const [editing, setEditing] = useState<EditorInit | null>(null);
  // "Reply with meeting" from a conversation: /calendar?meet=1&title=…&guests=a,b opens a prefilled new event.
  const [params, setParams] = useSearchParams();
  useEffect(() => {
    if (params.get("meet") !== "1") return;
    setEditing({
      event: null, start: dayjs().tz(tz).add(1, "hour").startOf("hour"), allDay: false,
      prefill: { summary: params.get("title") ?? "", guests: (params.get("guests") ?? "").split(",").filter(Boolean).slice(0, 100) },
    });
    setParams({}, { replace: true });
  }, [params, setParams, tz]);

  const settings = useSettings();
  const workDays = settings?.workDays ?? [1, 2, 3, 4, 5];
  const days = useMemo(() => visibleDays(view, anchor, weekStart, workDays), [view, anchor, weekStart, workDays.join()]); // eslint-disable-line react-hooks/exhaustive-deps
  const from = days[0]!.toISOString();
  const to = addDays(days[days.length - 1]!, 1).toISOString();
  const own = useQuery({ queryKey: calendarKeys.range(from, to), queryFn: () => calendarApi.list(from, to) });
  // Calendars others shared with the user, shown over their own (Outlook: several calendars side by side).
  const shares = useQuery({ queryKey: [...calendarKeys.all, "shares"], queryFn: calendarApi.shares });
  const [shown, setShown] = useState<string[]>([]);
  const [ownShown, setOwnShown] = useState(true);
  // Outlook: the small month and the list of calendars beside the calendar, where there is room.
  const sidePane = Grid.useBreakpoint().lg === true;
  const withMe = shares.data?.withMe ?? [];
  const sharedCalendars = withMe.filter((s) => shown.includes(s.userId));
  const others = useQueries({
    queries: sharedCalendars.map((s) => ({
      queryKey: [...calendarKeys.range(from, to), s.userId],
      queryFn: async () => (await calendarApi.list(from, to, s.userId)).map((e): CalendarEvent => ({ ...e, owner: s, color: e.color ?? sharedColor(withMe, s.userId) })),
    })),
  });
  // Outlook "Add a global calendar": the Vietnamese lunar date of each visible day.
  const firstDay = days[0]!.format("YYYY-MM-DD");
  const lastDay = days[days.length - 1]!.format("YYYY-MM-DD");
  const lunarDays = useQuery({
    queryKey: [...calendarKeys.all, "lunar", firstDay, lastDay],
    queryFn: () => calendarApi.lunar(firstDay, lastDay),
    enabled: settings?.showLunarDates === true,
    staleTime: Infinity,
  });
  const lunar = useMemo(() => {
    const map = new Map<string, string>();
    for (const l of settings?.showLunarDates ? lunarDays.data ?? [] : []) map.set(l.date, lunarLabel(l, t));
    return map;
  }, [lunarDays.data, settings?.showLunarDates, t]);
  // Outlook "Conditional formatting": the colour shown, not the event's own (editing still sees that one).
  const formatting = settings?.calendarFormatting ?? [];
  const events = {
    isPending: own.isPending,
    data: [...(ownShown || !sidePane ? own.data ?? [] : []), ...others.flatMap((q) => q.data ?? [])].sort((a, b) => a.start.localeCompare(b.start))
      .map((e) => { const c = formatColor(e, formatting); return c ? { ...e, formatColor: c } : e; }),
  };

  const title = useMemo(() => {
    if (view === "month") return new Intl.DateTimeFormat(fmt.locale, { timeZone: tz, month: "long", year: "numeric" }).format(anchor.toDate());
    if (view === "day") return new Intl.DateTimeFormat(fmt.locale, { timeZone: tz, dateStyle: "full" }).format(anchor.toDate());
    const f = new Intl.DateTimeFormat(fmt.locale, { timeZone: tz, day: "numeric", month: "short", year: "numeric" });
    return `${f.format(days[0]!.toDate())} – ${f.format(days[days.length - 1]!.toDate())}`;
  }, [view, anchor, days, fmt.locale, tz]);

  const byDate = useMemo(() => {
    const map = new Map<string, CalendarEvent[]>();
    for (const e of events.data ?? []) {
      for (const d of eventDates(e, tz)) map.set(d, [...(map.get(d) ?? []), e]);
    }
    return map;
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [own.data, ownShown, sidePane, others.map((q) => q.dataUpdatedAt).join(), tz, JSON.stringify(formatting)]);

  // Outlook: a new event is on the day being looked at, unless today is in view.
  const newEvent = () => {
    const next = dayjs().tz(tz).add(1, "hour").startOf("hour");
    const today = dayjs().tz(tz).format("YYYY-MM-DD");
    newAt(days.some((d) => d.format("YYYY-MM-DD") === today) ? next : dayjs.tz(`${anchor.format("YYYY-MM-DD")}T${next.format("HH:mm")}`, tz));
  };
  const newAt = (start: Dayjs, allDay = false) => setEditing({ event: null, start, allDay });

  const groups = withMe.length > 0 && <CalendarGroups shown={shown} available={withMe.map((s) => s.userId)} onOpen={setShown} />;
  const goTo = (d: Dayjs) => setAnchor(dayjs.tz(d.format("YYYY-MM-DD"), tz).hour(12));

  const page = (
    <section className="bm-cal" aria-labelledby="cal-title">
      <div className="bm-cal-toolbar" role="toolbar" aria-label={t("calendar.toolbar")}>
        <Button type="primary" icon={<PlusOutlined />} onClick={newEvent}>{t("calendar.newEvent")}</Button>
        <Button onClick={() => setAnchor(dayjs().tz(tz))}>{t("calendar.today")}</Button>
        <Button type="text" icon={<LeftOutlined className="bm-flip-rtl" />} aria-label={t("calendar.previous")} onClick={() => setAnchor((a) => step(view, a, -1))} />
        <Button type="text" icon={<RightOutlined className="bm-flip-rtl" />} aria-label={t("calendar.next")} onClick={() => setAnchor((a) => step(view, a, 1))} />
        <DatePicker aria-label={t("calendar.goTo")} placeholder={t("calendar.goTo")} allowClear={false} format={dates.date}
          onChange={(d) => { if (d) goTo(d); }} />
        {/* Outlook "Print": the view as shown (day, week or month), without the toolbars. */}
        <Tooltip title={t("calendar.print")}>
          <Button type="text" icon={<PrinterOutlined />} aria-label={t("calendar.print")} onClick={() => window.print()} />
        </Tooltip>
        <Typography.Title level={4} id="cal-title" className="bm-cal-title">{title}</Typography.Title>
        {/* Outlook "Show week numbers". */}
        {settings?.showWeekNumbers && (
          <Tag className="bm-cal-week">{view === "month"
            ? t("calendar.weeks", { from: isoWeek(days[0]!), to: isoWeek(days[days.length - 1]!) })
            : t("calendar.week", { n: isoWeek(days[0]!) })}</Tag>
        )}
        {!sidePane && withMe.length > 0 && (
          <Select mode="multiple" allowClear maxTagCount="responsive" style={{ minInlineSize: 200 }} placeholder={t("calendar.share.others")}
            aria-label={t("calendar.share.others")} value={shown} onChange={setShown}
            options={withMe.map((s) => ({ value: s.userId, label: s.name }))} />
        )}
        {!sidePane && groups}
        <Segmented className="bm-cal-views" value={view} onChange={(v) => setView(v as CalendarView)} aria-label={t("calendar.view")}
          options={(["day", "workweek", "week", "month", "agenda"] as const).map((v) => ({ value: v, label: t(`calendar.views.${v}`) }))} />
        <CalendarSharing />
        <EmailCalendar tz={tz} />
      </div>
      {events.isPending ? <Spin /> : view === "agenda" ? (
        <Agenda days={days} byDate={byDate} tz={tz} onOpen={setOpen} lunar={lunar} />
      ) : view === "month" ? (
        <MonthGrid days={days} anchor={anchor} byDate={byDate} tz={tz} lunar={lunar} onOpen={setOpen} onDay={(d) => { setAnchor(d); setView("day"); }} onNew={(d) => newAt(d, true)} />
      ) : (
        <TimeGrid days={days} byDate={byDate} events={events.data ?? []} tz={tz} lunar={lunar} onOpen={setOpen} onNew={newAt}
          work={{ days: workDays, start: settings?.workStartHour ?? 8, end: settings?.workEndHour ?? 17 }} secondTz={settings?.secondTimeZone ?? null}
          scale={settings?.calendarTimeScale ?? 30} />
      )}
      {open && <EventDetails event={open} onClose={() => setOpen(null)} onEdit={(occurrence) => { const event = occurrence ? open : wholeSeries(open); setEditing({ event, start: dayjs(event.start).tz(tz), allDay: event.allDay, occurrence }); setOpen(null); }}
        onDuplicate={() => { setEditing({ event: open, start: dayjs(open.start).tz(tz), allDay: open.allDay, copy: true }); setOpen(null); }} />}
      {editing && <EventEditor key={editing.event?.id ?? "new"} initial={editing} tz={tz} onClose={() => setEditing(null)} />}
    </section>
  );
  // One tree for both widths: the event being written stays when the window gets wider or narrower.
  return (
    <div className={sidePane ? "bm-cal-layout" : undefined}>
      {sidePane && (
        <aside className="bm-cal-side" aria-label={t("calendar.sidePane")}>
          <MiniMonth anchor={anchor} inView={view === "month" ? days.filter((d) => d.month() === anchor.month()) : days} weekStart={weekStart} tz={tz} onDay={goTo} />
          <CalendarList title={t("calendar.mine")} entries={[{ id: "me", name: t("calendar.mineOnly"), color: eventColors.blue! }]}
            shown={ownShown ? ["me"] : []} onChange={(s) => setOwnShown(s.length > 0)} />
          {withMe.length > 0 && (
            <CalendarList title={t("calendar.share.others")} entries={withMe.map((s) => ({ id: s.userId, name: s.name, color: eventColors[sharedColor(withMe, s.userId)]! }))}
              shown={shown} onChange={setShown} extra={groups} />
          )}
        </aside>
      )}
      {page}
    </div>
  );
}

/** The series from its first time: saved with the start of the time that was opened, the times before it were gone (BUG-651). */
function wholeSeries(e: CalendarEvent): CalendarEvent {
  if (!e.recurring || !e.seriesStart) return e;
  return { ...e, start: e.seriesStart, end: new Date(Date.parse(e.seriesStart) + Date.parse(e.end) - Date.parse(e.start)).toISOString() };
}

function useTimeLabel() {
  const fmt = useUserFormat();
  return (iso: string) => new Intl.DateTimeFormat(fmt.locale, { timeZone: fmt.timeZone, timeStyle: "short", hourCycle: fmt.hourCycle ?? undefined }).format(new Date(iso));
}

function Chip({ e, onOpen }: { e: CalendarEvent; onOpen: (e: CalendarEvent) => void }) {
  const { t } = useTranslation();
  const time = useTimeLabel();
  const color = eventColors[e.formatColor ?? e.color ?? "blue"] ?? eventColors.blue;
  return (
    <button type="button" className={"bm-cal-chip" + showAsClass(e)} style={{ borderInlineStartColor: color }}
      onClick={(ev) => { ev.stopPropagation(); onOpen(e); }}>
      {!e.allDay && <span className="bm-cal-chip-time">{time(e.start)}</span>} {e.private && <LockOutlined aria-label={t("calendar.fields.private")} />} {eventTitle(e, t("calendar.privateEvent"))}
    </button>
  );
}

/** Outlook "Schedule": the next seven days as a list, every day with its events (or "Nothing planned"). */
/** A lunar date as Vietnamese calendars print it: the day, with the month on the first day of a month ("1/10", "1/6 nhuận"). */
function lunarLabel(l: LunarDate, t: TFunction): string {
  if (l.day !== 1) return String(l.day);
  return l.leap ? t("calendar.lunar.firstLeap", { day: l.day, month: l.month }) : t("calendar.lunar.first", { day: l.day, month: l.month });
}

function LunarTag({ label }: { label: string | undefined }) {
  const { t } = useTranslation();
  if (!label) return null;
  return <span className="bm-cal-lunar" title={t("calendar.lunar.title")}>{label}</span>;
}

function Agenda({ days, byDate, tz, onOpen, lunar }: {
  days: Dayjs[]; byDate: Map<string, CalendarEvent[]>; tz: string; onOpen: (e: CalendarEvent) => void; lunar: Map<string, string>;
}) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const time = useTimeLabel();
  const today = dayjs().tz(tz).format("YYYY-MM-DD");
  const dayName = new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", weekday: "long", day: "numeric", month: "long" });
  return (
    <ol className="bm-cal-agenda" aria-label={t("calendar.views.agenda")}>
      {days.map((d) => {
        const key = d.format("YYYY-MM-DD");
        const list = byDate.get(key) ?? [];
        return (
          <li key={key} className={key === today ? "bm-cal-agenda-today" : undefined}>
            <h3 className="bm-cal-agenda-day">{dayName.format(new Date(key + "T12:00:00Z"))} <LunarTag label={lunar.get(key)} /></h3>
            {list.length === 0 ? <Typography.Text type="secondary">{t("calendar.nothingPlanned")}</Typography.Text> : (
              <ul>
                {list.map((e) => (
                  <li key={e.id + e.start}>
                    <button type="button" className="bm-cal-agenda-item" onClick={() => onOpen(e)}
                      style={{ borderInlineStartColor: eventColors[e.formatColor ?? e.color ?? "blue"] ?? eventColors.blue }}>
                      <span className="bm-cal-agenda-time">{e.allDay ? t("calendar.allDay") : `${time(e.start)} – ${time(e.end)}`}</span>
                      <span className="bm-cal-agenda-title" dir="auto">{e.private && <LockOutlined />} {eventTitle(e, t("calendar.privateEvent"))}</span>
                      {e.location && <span className="bm-muted" dir="auto"><EnvironmentOutlined /> {e.location}</span>}
                      {e.owner && <Tag>{e.owner.name}</Tag>}
                    </button>
                  </li>
                ))}
              </ul>
            )}
          </li>
        );
      })}
    </ol>
  );
}

function MonthGrid({ days, anchor, byDate, tz, lunar, onOpen, onDay, onNew }: {
  days: Dayjs[]; anchor: Dayjs; byDate: Map<string, CalendarEvent[]>; tz: string; lunar: Map<string, string>;
  onOpen: (e: CalendarEvent) => void; onDay: (d: Dayjs) => void; onNew: (d: Dayjs) => void;
}) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const today = dayjs().tz(tz).format("YYYY-MM-DD");
  const weekday = new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", weekday: "short" });
  return (
    <div className="bm-cal-month" role="grid" aria-label={t("calendar.views.month")}>
      <div className="bm-cal-month-head" role="row">
        {days.slice(0, 7).map((d) => <div key={d.day()} role="columnheader">{weekday.format(new Date(Date.UTC(2026, 10, 1 + ((d.day() + 7) % 7))))}</div>)}
      </div>
      {Array.from({ length: 6 }, (_, w) => (
        <div key={w} className="bm-cal-month-row" role="row">
          {days.slice(w * 7, w * 7 + 7).map((d) => {
            const key = d.format("YYYY-MM-DD");
            const list = byDate.get(key) ?? [];
            return (
              <div key={key} role="gridcell" className={"bm-cal-cell" + (d.month() !== anchor.month() ? " bm-cal-other" : "") + (key === today ? " bm-cal-today" : "")}
                onDoubleClick={() => onNew(d)}>
                <button type="button" className="bm-cal-daynum" onClick={() => onDay(d)} aria-label={d.format("YYYY-MM-DD")}>{d.date()}</button>
                <LunarTag label={lunar.get(key)} />
                {list.slice(0, 3).map((e) => <Chip key={e.id + e.start} e={e} onOpen={onOpen} />)}
                {list.length > 3 && <button type="button" className="bm-cal-more" onClick={() => onDay(d)}>{t("calendar.more", { count: list.length - 3 })}</button>}
              </div>
            );
          })}
        </div>
      ))}
    </div>
  );
}

function TimeGrid({ days, byDate, events, tz, lunar, onOpen, onNew, work, secondTz, scale }: {
  days: Dayjs[]; byDate: Map<string, CalendarEvent[]>; events: CalendarEvent[]; tz: string; lunar: Map<string, string>;
  onOpen: (e: CalendarEvent) => void; onNew: (start: Dayjs, allDay?: boolean) => void;
  /** Outlook work days and hours: the rest of the grid is shaded. */
  work: { days: number[]; start: number; end: number };
  /** Outlook "Show a second time zone": another hour column. */
  secondTz: string | null;
  /** Outlook "Time scale": minutes per row. */
  scale: number;
}) {
  const HourPx = (60 / scale) * SlotPx;
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const time = useTimeLabel();
  const scroller = useRef<HTMLDivElement>(null);
  const [now, setNow] = useState(() => dayjs());
  useEffect(() => {
    scroller.current?.scrollTo({ top: Math.max(0, work.start - 1) * HourPx });
    const id = window.setInterval(() => setNow(dayjs()), 60_000);
    return () => window.clearInterval(id);
  }, []);
  const head = new Intl.DateTimeFormat(fmt.locale, { timeZone: tz, weekday: "short", day: "numeric" });
  const hourLabel = (h: number) => new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", hour: "numeric", hourCycle: fmt.hourCycle ?? undefined })
    .format(new Date(Date.UTC(2026, 0, 1, h)));
  const today = now.tz(tz).format("YYYY-MM-DD");
  const nowMinutes = now.tz(tz).hour() * 60 + now.tz(tz).minute();
  const firstDay = days[0]?.format("YYYY-MM-DD") ?? today;
  const second = secondTz && secondTz !== tz ? secondZoneLabels(firstDay, tz, secondTz, fmt.locale, fmt.hourCycle ?? undefined) : null;
  const gutters = second ? "56px 56px" : "56px";
  return (
    <div className="bm-cal-week" style={{ ["--bm-cal-days" as string]: days.length, ["--bm-cal-gutters" as string]: gutters }}>
      <div className="bm-cal-week-head">
        {second && <div className="bm-cal-zone" title={secondTz!}>{zoneName(secondTz!, fmt.locale)}</div>}
        <div className="bm-cal-zone" title={tz}>{second ? zoneName(tz, fmt.locale) : ""}</div>
        {days.map((d) => (
          <div key={d.valueOf()} className={"bm-cal-week-day" + (d.format("YYYY-MM-DD") === today ? " bm-cal-today" : "")}>{head.format(d.toDate())} <LunarTag label={lunar.get(d.format("YYYY-MM-DD"))} /></div>
        ))}
      </div>
      <div className="bm-cal-allday" aria-label={t("calendar.allDay")}>
        {second && <div />}
        <div className="bm-cal-gutter">{t("calendar.allDay")}</div>
        {days.map((d) => (
          <div key={d.valueOf()} className="bm-cal-allday-cell" onDoubleClick={() => onNew(d, true)}>
            {(byDate.get(d.format("YYYY-MM-DD")) ?? []).filter((e) => e.allDay).map((e) => <Chip key={e.id + e.start} e={e} onOpen={onOpen} />)}
          </div>
        ))}
      </div>
      <div className="bm-cal-scroll" ref={scroller}>
        {second && (
          <div className="bm-cal-hours bm-cal-hours-second" aria-label={t("calendar.secondZone", { zone: secondTz })}>
            {second.map((label, h) => <div key={h} className="bm-cal-hour" style={{ blockSize: HourPx }}>{h > 0 ? label : ""}</div>)}
          </div>
        )}
        <div className="bm-cal-hours">
          {Array.from({ length: 24 }, (_, h) => <div key={h} className="bm-cal-hour" style={{ blockSize: HourPx }}>{h > 0 ? hourLabel(h) : ""}</div>)}
        </div>
        {days.map((d) => {
          const key = d.format("YYYY-MM-DD");
          const placed = layoutDay(events.filter((e) => !e.allDay), d, tz);
          return (
            <div key={key} className="bm-cal-col" style={{ blockSize: 24 * HourPx, ["--bm-hour-px" as string]: `${HourPx}px`, ["--bm-slot-px" as string]: `${SlotPx}px` }} role="group" aria-label={head.format(d.toDate())}
              onClick={(ev) => {
                const y = ev.clientY - (ev.currentTarget as HTMLElement).getBoundingClientRect().top;
                const minutes = Math.min(1440 - scale, Math.floor((y / HourPx) * (60 / scale)) * scale);
                // By the clock: so many minutes after midnight is another hour on a day the clock changes.
                onNew(dayjs.tz(`${key}T${String(Math.floor(minutes / 60)).padStart(2, "0")}:${String(minutes % 60).padStart(2, "0")}`, tz));
              }}>
              {/* Outlook shades the time outside the work hours (and whole days off). */}
              {work.days.includes(d.day()) ? (
                <>
                  {work.start > 0 && <div className="bm-cal-offhours" style={{ insetBlockStart: 0, blockSize: work.start * HourPx }} aria-hidden />}
                  {work.end < 24 && <div className="bm-cal-offhours" style={{ insetBlockStart: work.end * HourPx, blockSize: (24 - work.end) * HourPx }} aria-hidden />}
                </>
              ) : <div className="bm-cal-offhours" style={{ insetBlockStart: 0, blockSize: 24 * HourPx }} aria-hidden />}
              {key === today && <div className="bm-cal-now" style={{ insetBlockStart: (nowMinutes / 60) * HourPx }} aria-hidden />}
              {placed.map((p) => {
                const color = eventColors[p.item.formatColor ?? p.item.color ?? "blue"] ?? eventColors.blue;
                return (
                  <button type="button" key={p.item.id + p.item.start} className={"bm-cal-event" + showAsClass(p.item)}
                    style={{ insetBlockStart: (p.top / 60) * HourPx, blockSize: Math.max(18, (p.height / 60) * HourPx - 2),
                      insetInlineStart: `calc(${(100 / p.columns) * p.column}% + 2px)`, inlineSize: `calc(${100 / p.columns}% - 4px)`,
                      backgroundColor: `color-mix(in srgb, ${color} 18%, var(--bm-surface))`, borderInlineStartColor: color }}
                    onClick={(ev) => { ev.stopPropagation(); onOpen(p.item); }}>
                    <span className="bm-strong">{p.item.private && <LockOutlined />} {eventTitle(p.item, t("calendar.privateEvent"))}</span>
                    <span className="bm-cal-event-time">{time(p.item.start)} – {time(p.item.end)}</span>
                    {p.item.location && <span className="bm-cal-event-time">{p.item.location}</span>}
                  </button>
                );
              })}
            </div>
          );
        })}
      </div>
    </div>
  );
}

function EventDetails({ event, onClose, onEdit, onDuplicate }: { event: CalendarEvent; onClose: () => void; onEdit: (occurrence?: string) => void; onDuplicate: () => void }) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const { message, modal } = App.useApp();
  const qc = useQueryClient();
  const severalDays = eventDates(event, fmt.timeZone).length > 1;
  const date = new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", dateStyle: "full" });
  const dateTime = new Intl.DateTimeFormat(fmt.locale, { timeZone: fmt.timeZone, dateStyle: "full", timeStyle: "short", hourCycle: fmt.hourCycle ?? undefined });
  const time = new Intl.DateTimeFormat(fmt.locale, { timeZone: fmt.timeZone, timeStyle: "short", hourCycle: fmt.hourCycle ?? undefined });
  const when = event.allDay
    ? date.format(new Date(event.start)) + (severalDays ? ` – ${date.format(new Date(Date.parse(event.end) - 1))}` : "")
    : `${dateTime.format(new Date(event.start))} – ${(severalDays ? dateTime : time).format(new Date(event.end))}`;
  const owner = event.owner;
  // A contact's birthday is changed in Contacts, not here.
  // A contact's birthday or anniversary: changed in Contacts.
  const birthday = event.kind === "BIRTHDAY" || event.kind === "ANNIVERSARY";
  const holiday = event.kind === "HOLIDAY";
  const navigate = useNavigate();
  const canChange = !birthday && !holiday && (!owner || (owner.permission === "EDIT" && event.attendees.length === 0));
  // Outlook "Forward": my own meetings and invitations (not birthdays, holidays or someone else's calendar).
  const canForward = !birthday && !holiday && !owner && event.status !== "CANCELLED";
  const [forwarding, setForwarding] = useState<string[] | null>(null);
  const [busy, once] = useOnce();
  const forward = () => once(() => {
    const list = (forwarding ?? []).map((a) => a.trim()).filter(Boolean);
    return calendarApi.forward(event.id, list).then(async () => {
      setForwarding(null);
      await qc.invalidateQueries({ queryKey: calendarKeys.all });
      message.success(t("calendar.forward.done", { count: list.length }));
    }, (e) => void message.error(e instanceof ApiError ? e.title : t("errors.actionFailed")));
  });
  const remove = (occurrence?: string) =>
    calendarApi.remove(event.id, occurrence, owner?.userId, tell.current).then(async () => {
      await qc.invalidateQueries({ queryKey: calendarKeys.all });
      message.success(t("calendar.deleted"));
      onClose();
    }, (e) => void message.error(e instanceof ApiError ? e.title : t("errors.actionFailed")));
  // Outlook: deleting a meeting one accepted tells its organizer, unless the person says not to (BUG-730).
  const answers = !event.isOrganizer && !owner && !!event.organizerEmail && !!event.myResponse && event.status !== "CANCELLED"
    && (event.recurring || new Date(event.end) > new Date());
  const tell = useRef(false);
  const tellBox = answers ? (
    <Checkbox defaultChecked onChange={(e) => { tell.current = e.target.checked; }}>
      {t("calendar.deleteTell", { name: event.organizerName || event.organizerEmail })}
    </Checkbox>
  ) : undefined;
  const askDelete = () => {
    tell.current = answers;
    if (!event.recurring) {
      modal.confirm({ title: t("calendar.deleteTitle"), content: event.isOrganizer && event.attendees.length > 0 ? t("calendar.deleteNotice") : tellBox,
        okButtonProps: { danger: true }, onOk: () => remove() });
      return;
    }
    const m = modal.confirm({
      title: t("calendar.deleteRecurring"), content: tellBox,
      footer: (
        <Space wrap style={{ marginBlockStart: 16 }}>
          <Button onClick={() => { m.destroy(); void remove(event.start); }}>{t("calendar.deleteThis")}</Button>
          <Button danger onClick={() => { m.destroy(); void remove(); }}>{t("calendar.deleteSeries")}</Button>
          <Button onClick={() => m.destroy()}>{t("common.cancel")}</Button>
        </Space>
      ),
    });
  };
  return (
    <Modal open title={eventTitle(event, t("calendar.privateEvent"))} onCancel={onClose} footer={
      <Space wrap>
        {event.isOrganizer && canChange && <Button icon={<EditOutlined />} onClick={() => {
          if (!event.recurring) { onEdit(); return; }
          // Outlook: "Open this occurrence" or "Open the series".
          const m = modal.confirm({
            title: t("calendar.editRecurring"),
            footer: (
              <Space wrap style={{ marginBlockStart: 16 }}>
                <Button onClick={() => { m.destroy(); onEdit(event.start); }}>{t("calendar.editThis")}</Button>
                <Button type="primary" onClick={() => { m.destroy(); onEdit(); }}>{t("calendar.editSeries")}</Button>
                <Button onClick={() => m.destroy()}>{t("common.cancel")}</Button>
              </Space>
            ),
          });
        }}>{t("calendar.edit")}</Button>}
        {canForward && <Button icon={<ShareAltOutlined />} onClick={() => setForwarding([])}>{t("calendar.forward.button")}</Button>}
        {/* Outlook "Duplicate event": a new event with the same details (my own events, not birthdays or holidays). */}
        {!birthday && !holiday && !owner && <Button icon={<CopyOutlined />} onClick={onDuplicate}>{t("calendar.duplicate")}</Button>}
        {canChange && <Button danger icon={<DeleteOutlined />} onClick={askDelete}>{t("calendar.delete")}</Button>}
        {birthday && <Button icon={<ContactsOutlined />} onClick={() => navigate(`/contacts?q=${encodeURIComponent(event.organizerName ?? "")}`)}>{t("calendar.openContact")}</Button>}
      </Space>
    }>
      {forwarding !== null && (
        <Modal open title={t("calendar.forward.title")} onCancel={() => setForwarding(null)} onOk={() => void forward()} confirmLoading={busy} okText={t("calendar.forward.send")}
          okButtonProps={{ disabled: forwarding.length === 0 }} destroyOnHidden afterOpenChange={focusField}>
          <Typography.Paragraph type="secondary">{t(event.isOrganizer ? "calendar.forward.hintOrganizer" : "calendar.forward.hintGuest")}</Typography.Paragraph>
          <GuestSelect value={forwarding} label={t("calendar.forward.to")} placeholder={t("calendar.forward.to")} onChange={(v) => setForwarding(v.slice(0, 20))} />
        </Modal>
      )}
      <Space direction="vertical" size={6} style={{ inlineSize: "100%" }}>
        {owner && <Tag>{t("calendar.share.ofOwner", { name: owner.name })}</Tag>}
        <Typography.Text><CalendarOutlined /> {when} {event.recurring && <Tooltip title={t("invite.recurring")}><SyncOutlined aria-label={t("invite.recurring")} /></Tooltip>}</Typography.Text>
        {event.location && <Typography.Text><EnvironmentOutlined /> {event.location}</Typography.Text>}
        {!event.isOrganizer && event.organizerEmail && <Typography.Text type="secondary">{t("invite.organizer", { name: event.organizerName || event.organizerEmail })}</Typography.Text>}
        {event.myResponse && <Typography.Text type="secondary">{t(`invite.yours.${event.myResponse}`)}</Typography.Text>}
        {event.attendees.length > 0 && (
          <div>
            <Typography.Text type="secondary"><TeamOutlined /> {t("invite.attendees", { count: event.attendees.length })}</Typography.Text>
            <ul className="bm-cal-guests">
              {event.attendees.map((a) => (
                <li key={a.address}>{a.name || a.address} <Tag>{t(`calendar.response.${a.response ?? "NEEDS-ACTION"}`)}</Tag></li>
              ))}
            </ul>
          </div>
        )}
        {event.description && <Typography.Paragraph className="bm-pre-wrap">{event.description}</Typography.Paragraph>}
      </Space>
    </Modal>
  );
}

interface EditorValues {
  summary: string;
  allDay: boolean;
  start: Dayjs;
  end: Dayjs;
  repeat: RepeatKind;
  location?: string;
  guests: string[];
  reminder: number | null;
  color: string;
  description?: string;
  showAs: ShowAs;
  private: boolean;
}

/** Picker values are wall times in the user's zone (the browser's zone may differ). */

interface EditorInit {
  event: CalendarEvent | null;
  start: Dayjs;
  allDay: boolean;
  prefill?: { summary: string; guests: string[] };
  /** Outlook "Duplicate event": the editor starts from this event but saves a new one. */
  copy?: boolean;
  /** Outlook "Open this occurrence": the start of the one time being changed. */
  occurrence?: string;
}

function EventEditor({ initial, tz, onClose }: { initial: EditorInit; tz: string; onClose: () => void }) {
  const { t } = useTranslation();
  const { message, modal } = App.useApp();
  const qc = useQueryClient();
  const dates = usePickerFormats();
  const [form] = Form.useForm<EditorValues>();
  const [busy, setBusy] = useState(false);
  // The event being edited; for a duplicate, only the source of the values (the copy is a new event).
  const src = initial.event;
  const e = initial.copy ? null : src;
  // Outlook "Default reminders" for new events.
  const settings = useSettings();
  const defaultReminder = settings?.defaultReminderMinutes ?? null;
  // Outlook "Recurrence…" dialog: a custom rule made here, or the event's own rule when the dialog can show it.
  const [custom, setCustom] = useState<string | null>(repeatKind(src?.recurrenceRule ?? null) === "custom" ? src!.recurrenceRule : null);
  const [editingRule, setEditingRule] = useState<RepeatRule | null>(null);
  // The rule made in the dialog: its last day is written when saving, for the calendar's zone or an all-day event (BUG-606).
  const [dialogRule, setDialogRule] = useState<RepeatRule | null>(null);
  const ruleZone = src?.allDay ? "UTC" : tz;
  const seriesTime = src && !src.allDay ? { at: src.start, zone: src.timeZone } : undefined;
  const customRule = dialogRule ?? rruleToRepeat(custom, ruleZone, seriesTime);
  const weekStart = useMe().weekStart ?? 1;
  const repeatLabel = useRepeatLabel();
  // Outlook "Room Finder": adding a room puts its address among the guests; it answers at once when the meeting is saved.
  const rooms = useQuery({ queryKey: ["calendar-rooms"], queryFn: calendarApi.rooms, staleTime: 5 * 60_000 });
  const allDay = Form.useWatch("allDay", form) ?? initial.allDay;
  // Scheduling assistant (Outlook): guests of the organisation free or busy at the chosen time.
  const guests = (Form.useWatch("guests", form) as string[] | undefined) ?? [];
  const watchStart = Form.useWatch("start", form) as Dayjs | undefined;
  const watchEnd = Form.useWatch("end", form) as Dayjs | undefined;
  const span = watchStart && watchEnd && !allDay ? { s: fromPicker(watchStart, tz).toISOString(), e: fromPicker(watchEnd, tz).toISOString() } : null;
  const validGuests = guests.map((g) => g.trim().toLowerCase()).filter((g) => /^[^\s@]+@[^\s@]+$/.test(g)).slice(0, 20);
  const freeBusy = useQuery({
    queryKey: ["freebusy", validGuests.join(","), span?.s, span?.e],
    // The meeting's own time: asked for its first day only, a guest busy after midnight looked free (BUG-605).
    queryFn: () => calendarApi.freeBusy(validGuests, span!.s, span!.e),
    enabled: span !== null && validGuests.length > 0 && span.s < span.e && dayjs(span.e).diff(dayjs(span.s), "day") < 1,
  });
  const start = src ? (src.allDay ? dayjs.utc(src.start) : dayjs(src.start).tz(tz)) : initial.start;
  const end = src ? (src.allDay ? dayjs.utc(src.end).subtract(1, "day") : dayjs(src.end).tz(tz)) : initial.allDay ? initial.start : initial.start.add(30, "minute");
  const initialValues: EditorValues = {
    summary: src?.summary ?? initial.prefill?.summary ?? "", allDay: initial.allDay,
    start: src?.allDay ? dayjs(start.format("YYYY-MM-DD")) : toPicker(start, tz), end: src?.allDay ? dayjs(end.format("YYYY-MM-DD")) : toPicker(end, tz),
    repeat: repeatKind(src?.recurrenceRule ?? null), location: src?.location ?? undefined, guests: src?.attendees.map((a) => a.address) ?? initial.prefill?.guests ?? [],
    reminder: src ? src.reminderMinutes : defaultReminder, color: src?.color ?? "blue", description: src?.description ?? undefined,
    showAs: src?.showAs ?? "BUSY", private: src?.private ?? false,
  };

  const previousStart = useRef<Dayjs>(initialValues.start);
  // From "all day" to a time: both dates stood at midnight, so the end was not after the start, or the last day was lost.
  const onAllDay = (on: boolean) => {
    const [from, until] = [form.getFieldValue("start") as Dayjs, form.getFieldValue("end") as Dayjs];
    if (on || [from, until].some((d) => d.format("HH:mm") !== "00:00")) return;
    const begin = from.hour(settings?.workStartHour ?? 8);
    form.setFieldsValue({ start: begin, end: until.hour(begin.hour()).minute(30) });
    previousStart.current = begin;
  };

  const save = async (v: EditorValues) => {
    const input: EventInput = {
      summary: v.summary.trim(),
      location: v.location?.trim() || null,
      description: v.description?.trim() || null,
      start: v.allDay ? `${v.start.format("YYYY-MM-DD")}T00:00:00Z` : fromPicker(v.start, tz).toISOString(),
      end: v.allDay ? `${v.end.add(1, "day").format("YYYY-MM-DD")}T00:00:00Z` : fromPicker(v.end, tz).toISOString(),
      allDay: v.allDay,
      timeZone: tz,
      recurrenceRule: v.repeat === "custom" && dialogRule ? repeatToRrule(dialogRule, v.allDay ? "UTC" : tz, weekStart)
        : v.repeat === "custom" && custom && src && src.allDay !== v.allDay ? untilInZone(custom, ruleZone, v.allDay ? "UTC" : tz, seriesTime)
          : ruleFor(v.repeat, custom ?? e?.recurrenceRule ?? null),
      attendees: v.guests.map((address) => ({ name: e?.attendees.find((a) => a.address === address)?.name ?? null, address: address.trim() })),
      reminderMinutes: v.reminder,
      color: v.color,
      showAs: v.showAs,
      private: v.private,
    };
    // A series made in another zone keeps it while its times stay: with the editor's zone instead, a changed title moved it by an hour
    // for everybody once summer time began or ended (BUG-722).
    if (src && src.allDay === input.allDay && Date.parse(src.start) === Date.parse(input.start) && (src.recurrenceRule ?? null) === (input.recurrenceRule ?? null)) {
      input.timeZone = src.timeZone;
    }
    // Outlook: when only the guest list of a meeting changed, updates may go to the added or removed guests only.
    const guestsBefore = new Set((e?.attendees ?? []).map((a) => a.address.toLowerCase()));
    const guestsNow = new Set(input.attendees.map((a) => a.address.toLowerCase()));
    const guestsChanged = guestsBefore.size !== guestsNow.size || [...guestsNow].some((a) => !guestsBefore.has(a));
    const detailsSame = !!e && e.summary === input.summary && (e.location ?? null) === input.location && (e.description ?? null) === input.description
      && Date.parse(e.start) === Date.parse(input.start) && Date.parse(e.end) === Date.parse(input.end) && e.allDay === input.allDay
      && (e.recurrenceRule ?? null) === (input.recurrenceRule ?? null);
    if (e?.isOrganizer && guestsChanged && detailsSame && guestsBefore.size > 0) {
      input.updateOnlyChanged = await new Promise<boolean>((resolve) => modal.confirm({
        title: t("calendar.updates.title"), content: t("calendar.updates.body"),
        okText: t("calendar.updates.changed"), cancelText: t("calendar.updates.all"),
        keyboard: false, // Esc was "all guests" (BUG-650)
        onOk: () => resolve(true), onCancel: () => resolve(false),
      }));
    }
    setBusy(true);
    try {
      if (e && initial.occurrence) await calendarApi.update(e.id, { ...input, recurrenceRule: null }, e.owner?.userId, initial.occurrence);
      else if (e) await calendarApi.update(e.id, input, e.owner?.userId);
      else await calendarApi.create(input);
      await qc.invalidateQueries({ queryKey: calendarKeys.all });
      message.success(input.attendees.length > 0 ? t("calendar.savedInvited", { count: input.attendees.length }) : t("calendar.saved"));
      onClose();
    } catch (err) {
      message.error(err instanceof ApiError ? err.title : t("errors.actionFailed"));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal open title={e ? t("calendar.editEvent") : t("calendar.newEvent")} onCancel={onClose} okText={t("calendar.save")}
      okButtonProps={{ loading: busy }} onOk={() => form.submit()} destroyOnHidden afterOpenChange={focusField}>
      <Form form={form} layout="vertical" initialValues={initialValues} onFinish={(v) => void save(v)} requiredMark={false}>
        <Form.Item name="summary" label={t("calendar.fields.title")} rules={[{ required: true, whitespace: true, message: t("calendar.fields.titleRequired") }, { max: 500 }]}>
          <Input dir="auto" />
        </Form.Item>
        <Form.Item name="allDay" label={t("calendar.allDay")} valuePropName="checked"><Switch onChange={onAllDay} /></Form.Item>
        <Space wrap>
          <Form.Item name="start" label={t("calendar.fields.start")} rules={[{ required: true }]}>
            <DatePicker showTime={allDay ? false : { format: dates.time, minuteStep: 5 }} format={allDay ? dates.date : dates.dateTime} allowClear={false}
              onChange={(v) => {
                // Keep the length when the start moves (the form already holds the new start here, so use the previous one).
                if (!v) return;
                // Counted as the clock shows it: over a change of the computer's clock, an hour more or less took a day off an all-day event.
                const wall = (d: Dayjs) => dayjs.utc(d.format("YYYY-MM-DDTHH:mm"));
                const len = wall(form.getFieldValue("end") as Dayjs).diff(wall(previousStart.current), "minute");
                form.setFieldValue("end", dayjs(wall(v).add(len > 0 ? len : allDay ? 0 : 30, "minute").format("YYYY-MM-DDTHH:mm")));
                previousStart.current = v;
                void form.validateFields(["end"]).catch(() => undefined);
              }} />
          </Form.Item>
          <Form.Item name="end" label={t("calendar.fields.end")} dependencies={["start"]} rules={[{ required: true }, ({ getFieldValue }) => ({
            validator: (_, value: Dayjs) => !value || (allDay ? !value.isBefore(getFieldValue("start"), "day") : value.isAfter(getFieldValue("start")))
              ? Promise.resolve() : Promise.reject(new Error(t("calendar.fields.endAfterStart"))),
          })]}>
            <DatePicker showTime={allDay ? false : { format: dates.time, minuteStep: 5 }} format={allDay ? dates.date : dates.dateTime} allowClear={false} />
          </Form.Item>
        </Space>
        <Form.Item name="repeat" label={t("calendar.fields.repeat")} hidden={!!initial.occurrence} dependencies={["start"]} rules={initial.occurrence ? [] : [{
          validator: (_, kind: RepeatKind) => (kind === "custom" && customRule && endsBeforeItBegins(customRule, (form.getFieldValue("start") as Dayjs).format("YYYY-MM-DD"), weekStart)
            ? Promise.reject(new Error(t("calendar.repeat.endsBefore"))) : Promise.resolve()),
        }]}>
          <Select aria-label={t("calendar.fields.repeat")}
            onSelect={(k: RepeatKind | "dialog") => {
              if (k !== "dialog") return;
              const current = form.getFieldValue("repeat") as RepeatKind;
              const from = (custom ? customRule : rruleToRepeat(ruleFor(current, custom)))
                ?? { unit: "WEEKLY", interval: 1, days: [], until: null, count: null, nth: null };
              setEditingRule(from);
              setTimeout(() => form.setFieldValue("repeat", current));
            }}
            options={[
              ...(["none", "daily", "weekdays", "weekly", "monthly", "yearly"] as RepeatKind[]).map((k) => ({ value: k, label: t(`calendar.repeat.${k}`) })),
              ...(custom ? [{ value: "custom", label: customRule ? repeatLabel(formatRepeat(customRule)) : t("calendar.repeat.custom") }] : []),
              { value: "dialog", label: t("calendar.repeat.dialog") },
            ]} />
        </Form.Item>
        {editingRule && (
          <RepeatEditor initial={editingRule} start={(form.getFieldValue("start") as Dayjs).format("YYYY-MM-DD")} onCancel={() => setEditingRule(null)} onOk={(r) => {
            const rule = repeatToRrule(r, "UTC", weekStart);
            setEditingRule(null);
            const simple = repeatKind(rule);
            if (simple === "custom") {
              setCustom(rule);
              setDialogRule(r);
            }
            form.setFieldValue("repeat", simple);
          }} />
        )}
        <Form.Item name="location" label={t("calendar.fields.location")}><Input dir="auto" maxLength={500} /></Form.Item>
        {(rooms.data?.length ?? 0) > 0 && (
          <Form.Item label={t("calendar.rooms.add")}>
            <Select showSearch allowClear value={null} placeholder={t("calendar.rooms.placeholder")} aria-label={t("calendar.rooms.add")}
              filterOption={(typed, o) => fold(String(o?.label ?? "")).includes(fold(typed.trim()))}
              onChange={(email: string | null) => {
                if (!email) return;
                const current = (form.getFieldValue("guests") as string[] | undefined) ?? [];
                if (!current.includes(email)) form.setFieldValue("guests", [...current, email]);
                const room = rooms.data!.find((r) => r.email === email);
                if (room && !form.getFieldValue("location")) form.setFieldValue("location", [room.name, room.location].filter(Boolean).join(", "));
              }}
              options={rooms.data!.map((r) => ({ value: r.email, label: [r.name, r.capacity ? t("calendar.rooms.seats", { count: r.capacity }) : null, r.location].filter(Boolean).join(" · ") }))} />
          </Form.Item>
        )}
        <Form.Item name="guests" label={t("calendar.fields.guests")} extra={t("calendar.fields.guestsHint")} rules={[{
          validator: (_, v: string[]) => (v ?? []).every((a) => /^[^\s@]+@[^\s@]+$/.test(a.trim())) ? Promise.resolve() : Promise.reject(new Error(t("calendar.fields.badGuest"))),
        }]}>
          <GuestSelect label={t("calendar.fields.guests")} />
        </Form.Item>
        {span && freeBusy.data && validGuests.length > 0 && (
          <div className="bm-cal-availability" aria-live="polite">
            {validGuests.map((g) => {
              const a = availability(freeBusy.data.find((f) => f.address === g), span.s, span.e);
              return <Tag key={g} color={a === "busy" ? "red" : a === "free" ? "green" : undefined}>{g}: {t(`calendar.availability.${a}`)}</Tag>;
            })}
          </div>
        )}
        <Space wrap>
          <Form.Item name="reminder" label={t("calendar.fields.reminder")}>
            <Select style={{ minInlineSize: 160 }} options={[null, 0, 5, 10, 15, 30, 60, 120, 1440].map((m) => ({ value: m, label: m === null ? t("calendar.reminder.none") : t("calendar.reminder.before", { count: m }) }))} />
          </Form.Item>
          <Form.Item name="showAs" label={t("calendar.fields.showAs")}>
            <Select style={{ minInlineSize: 150 }} options={showAsValues.map((s) => ({
              value: s, label: <span><span className={`bm-cal-showas bm-cal-showas-${s.toLowerCase()}`} aria-hidden /> {t(`calendar.showAs.${s}`)}</span>,
            }))} />
          </Form.Item>
          <Form.Item name="private" label={t("calendar.fields.private")} valuePropName="checked">
            <Switch checkedChildren={<LockOutlined />} />
          </Form.Item>
          <Form.Item name="color" label={t("calendar.fields.color")}>
            <Select style={{ minInlineSize: 140 }} options={Object.entries(eventColors).map(([k, c]) => ({
              value: k, label: <span><span className="bm-cal-swatch" style={{ background: c }} aria-hidden /> {t(`calendar.colors.${k}`)}</span>,
            }))} />
          </Form.Item>
        </Space>
        <Form.Item name="description" label={t("calendar.fields.description")}><Input.TextArea rows={3} maxLength={8000} dir="auto" /></Form.Item>
      </Form>
    </Modal>
  );
}
