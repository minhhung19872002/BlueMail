import { useState } from "react";
import { App, Button, Checkbox, Drawer, Empty, Input, Segmented, Spin, Tooltip, Typography } from "antd";
import { LeftOutlined, RightOutlined, StarFilled, StarOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { useNavigate } from "react-router-dom";
import dayjs from "dayjs";
import { useUserFormat } from "../session";
import { calendarApi, calendarKeys, type CalendarEvent } from "../modules/calendar/calendarApi";
import { eventColors, eventDates, eventTitle } from "../modules/calendar/calendarView";
import { taskKeys, tasksApi, type TaskItem } from "../modules/tasks/tasksApi";

/** Events of one day (YYYY-MM-DD in the user's zone), all-day first, then by start (exported for tests). */
export function eventsOfDay(events: CalendarEvent[], day: string, tz: string): CalendarEvent[] {
  return events.filter((e) => e.status !== "CANCELLED" && eventDates(e, tz).includes(day))
    .sort((a, b) => (a.allDay === b.allDay ? a.start.localeCompare(b.start) : a.allDay ? -1 : 1));
}

/**
 * Outlook "My Day": a pane beside mail with the day's calendar and the to-do list, so the user sees both without
 * leaving the inbox.
 */
export function MyDay({ open, onClose }: { open: boolean; onClose: () => void }) {
  const { t } = useTranslation();
  const [tab, setTab] = useState<"calendar" | "todo">("calendar");
  return (
    <Drawer open={open} onClose={onClose} mask={false} width={340} title={t("myDay.title")} className="bm-myday" rootClassName="bm-myday-root" destroyOnHidden
      extra={<Segmented size="small" value={tab} onChange={(v) => setTab(v as "calendar" | "todo")}
        options={[{ value: "calendar", label: t("myDay.calendar") }, { value: "todo", label: t("myDay.todo") }]} />}>
      {tab === "calendar" ? <DayAgenda /> : <TodoList />}
    </Drawer>
  );
}

function DayAgenda() {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const navigate = useNavigate();
  const tz = fmt.timeZone;
  const [day, setDay] = useState(() => dayjs().tz(tz).startOf("day"));
  const from = day.toISOString();
  const to = day.add(1, "day").toISOString();
  const events = useQuery({ queryKey: calendarKeys.range(from, to), queryFn: () => calendarApi.list(from, to) });
  const key = day.format("YYYY-MM-DD");
  const isToday = key === dayjs().tz(tz).format("YYYY-MM-DD");
  const title = new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", weekday: "long", day: "numeric", month: "long" }).format(new Date(key + "T12:00:00Z"));
  const time = (iso: string) => new Intl.DateTimeFormat(fmt.locale, { timeZone: tz, timeStyle: "short", hourCycle: fmt.hourCycle ?? undefined }).format(new Date(iso));
  const list = eventsOfDay(events.data ?? [], key, tz);

  return (
    <div className="bm-myday-cal">
      <div className="bm-myday-nav">
        <Button type="text" size="small" icon={<LeftOutlined className="bm-flip-rtl" />} aria-label={t("myDay.prevDay")} onClick={() => setDay((d) => d.subtract(1, "day"))} />
        <Typography.Text strong className="bm-myday-date">{title}</Typography.Text>
        <Button type="text" size="small" icon={<RightOutlined className="bm-flip-rtl" />} aria-label={t("myDay.nextDay")} onClick={() => setDay((d) => d.add(1, "day"))} />
        {!isToday && <Button size="small" onClick={() => setDay(dayjs().tz(tz).startOf("day"))}>{t("calendar.today")}</Button>}
      </div>
      {events.isPending ? <Spin /> : list.length === 0 ? (
        <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={t("calendar.nothingPlanned")} />
      ) : (
        <ul className="bm-myday-list" aria-label={title}>
          {list.map((e) => (
            <li key={e.id + e.start}>
              <button type="button" className="bm-cal-agenda-item" style={{ borderInlineStartColor: eventColors[e.color ?? "blue"] ?? eventColors.blue }}
                onClick={() => navigate("/calendar")}>
                <span className="bm-cal-agenda-time">{e.allDay ? t("calendar.allDay") : `${time(e.start)} – ${time(e.end)}`}</span>
                <span className="bm-cal-agenda-title" dir="auto">{eventTitle(e, t("calendar.privateEvent"))}</span>
                {e.location && <span className="bm-muted" dir="auto">{e.location}</span>}
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

function TodoList() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const tasks = useQuery({ queryKey: taskKeys.view("my"), queryFn: () => tasksApi.list("my") });
  const [title, setTitle] = useState("");
  const refresh = () => qc.invalidateQueries({ queryKey: taskKeys.all });

  const add = async () => {
    const value = title.trim();
    if (!value) return;
    setTitle(""); // at once (BUG-632)
    try {
      await tasksApi.create({ title: value, notes: null, dueDate: null, important: false, completed: false });
      await refresh();
    } catch {
      setTitle((now) => now || value);
      message.error(t("errors.actionFailed"));
    }
  };
  const change = async (task: TaskItem, patch: { completed?: boolean; important?: boolean }) => {
    try {
      await tasksApi.update(task.id, patch);
      await refresh();
    } catch {
      message.error(t("errors.actionFailed"));
    }
  };
  const open = (tasks.data ?? []).filter((x) => !x.completedAt);

  return (
    <div className="bm-myday-todo">
      <Input value={title} onChange={(e) => setTitle(e.target.value)} onPressEnter={() => void add()} maxLength={500} dir="auto"
        placeholder={t("tasks.addPlaceholder")} aria-label={t("tasks.addPlaceholder")} />
      {tasks.isPending ? <Spin /> : open.length === 0 ? (
        <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={t("myDay.noTasks")} />
      ) : (
        <ul className="bm-myday-list">
          {open.map((task) => (
            <li key={task.id} className="bm-myday-task">
              <Checkbox checked={!!task.completedAt} aria-label={t("tasks.markDone", { title: task.title })} onChange={() => void change(task, { completed: true })} />
              <span className="bm-myday-task-title" dir="auto">{task.title}</span>
              <Tooltip title={task.important ? t("tasks.unimportant") : t("tasks.important")}>
                <Button type="text" size="small" icon={task.important ? <StarFilled className="bm-star-on" /> : <StarOutlined />}
                  aria-pressed={task.important} aria-label={task.important ? t("tasks.unimportant") : t("tasks.important")}
                  onClick={() => void change(task, { important: !task.important })} />
              </Tooltip>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}
