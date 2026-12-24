import { api } from "../../api/client";

// To-dos (docs/05-api.md "Tasks").

export type TaskView = "my" | "important" | "planned" | "completed";

export interface TaskItem {
  id: string;
  title: string;
  notes: string | null;
  /** YYYY-MM-DD */
  dueDate: string | null;
  important: boolean;
  completedAt: string | null;
  messageId: string | null;
  threadId: string | null;
  createdAt: string;
  /** Outlook "Categorize": a colour name of the calendar palette. */
  category: string | null;
  /** Assigned within the organisation: the assignee's name on the assigner's task, the assigner's on the copy. */
  assignedTo: string | null;
  assignedBy: string | null;
  /** ISO time to be reminded at (Outlook task reminder). */
  reminderAt: string | null;
  /** Outlook / To Do "Repeat"; null = once. */
  recurrence: TaskRecurrence | null;
  /** To Do "Steps": a checklist inside the task. */
  steps: TaskStep[];
  /** Outlook task details: start date, status and % complete. */
  startDate: string | null;
  status: TaskStatus | null;
  percentComplete: number;
}

export const taskStatuses = ["NOT_STARTED", "IN_PROGRESS", "WAITING", "DEFERRED", "COMPLETED"] as const;
export type TaskStatus = (typeof taskStatuses)[number];

export interface TaskStep {
  id: string;
  title: string;
  done: boolean;
}

/** "2/5" for the list, or null without steps. */
export const stepsLabel = (steps: TaskStep[] | undefined): string | null =>
  steps && steps.length > 0 ? `${steps.filter((s) => s.done).length}/${steps.length}` : null;

export const taskRecurrences = ["DAILY", "WEEKDAYS", "WEEKLY", "MONTHLY", "YEARLY"] as const;
/** One of the simple choices, or a custom rule such as "WEEKLY;INTERVAL=2;BYDAY=MO,WE;UNTIL=2027-01-31" (server TaskRecurrence). */
export type TaskRecurrence = string;

export type RepeatUnit = "DAILY" | "WEEKLY" | "MONTHLY" | "YEARLY";

/** Outlook "Task Recurrence": every `interval` units, on `days` (0 = Sunday; weeks only), until a date (inclusive). */
export interface RepeatRule {
  unit: RepeatUnit;
  interval: number;
  days: number[];
  until: string | null;
  /** Occurrences left counting this one (Outlook "End after N occurrences"); null = not counted. */
  count?: number | null;
  /** Outlook "Regenerate new task … after each task is completed" (FROM=COMPLETION, no week days). */
  fromCompletion?: boolean;
  /** Months only: the Nth (1-4, -1 = last) of days[0], "the second Monday". */
  nth?: number | null;
  /** Months and years: the day (29-31) the series returns to after a shorter month; the server writes it. */
  day?: number | null;
}

const dayCodes = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];
const mondayFirst = (d: number) => (d + 6) % 7;

/** The rule, or null when the server would refuse it. */
export function parseRepeat(text: string | null | undefined): RepeatRule | null {
  if (!text || text.length > 64) return null;
  if (text === "WEEKDAYS") return { unit: "WEEKLY", interval: 1, days: [1, 2, 3, 4, 5], until: null };
  const [unit = "", ...parts] = text.split(";");
  if (!["DAILY", "WEEKLY", "MONTHLY", "YEARLY"].includes(unit)) return null;
  const rule: RepeatRule = { unit: unit as RepeatUnit, interval: 1, days: [], until: null };
  const seen = new Set<string>();
  for (const part of parts) {
    const [key, value] = [part.slice(0, part.indexOf("=")), part.slice(part.indexOf("=") + 1)];
    if (!key || seen.has(key)) return null;
    seen.add(key);
    if (key === "INTERVAL" && /^\d{1,2}$/.test(value) && Number(value) >= 1) rule.interval = Number(value);
    else if (key === "BYDAY" && unit === "WEEKLY") {
      const days = value.split(",").map((c) => dayCodes.indexOf(c));
      if (days.some((d) => d < 0) || new Set(days).size !== days.length) return null;
      rule.days = days.sort((a, b) => mondayFirst(a) - mondayFirst(b));
    } else if (key === "BYDAY" && unit === "MONTHLY") {
      const m = /^(-1|[1-4])(SU|MO|TU|WE|TH|FR|SA)$/.exec(value);
      if (!m) return null;
      rule.nth = Number(m[1]);
      rule.days = [dayCodes.indexOf(m[2]!)];
    } else if (key === "UNTIL" && /^\d{4}-\d{2}-\d{2}$/.test(value)) rule.until = value;
    else if (key === "COUNT" && /^\d{1,3}$/.test(value) && Number(value) >= 1) rule.count = Number(value);
    else if (key === "DAY" && (unit === "MONTHLY" || unit === "YEARLY") && /^(29|30|31)$/.test(value)) rule.day = Number(value);
    else if (key === "FROM" && value === "COMPLETION") rule.fromCompletion = true;
    else return null;
  }
  return (rule.day && (rule.nth || rule.fromCompletion)) || (rule.until && rule.count) || (rule.fromCompletion && rule.days.length > 0) ? null : rule;
}

/** The one stored form of a rule (same as the server's). */
export function formatRepeat(r: RepeatRule): string {
  const days = [...new Set(r.days)].sort((a, b) => mondayFirst(a) - mondayFirst(b));
  const weekdays = r.unit === "WEEKLY" && days.length === 5 && !days.includes(0) && !days.includes(6);
  if (r.fromCompletion) days.length = 0;
  const day = r.day && (r.unit === "MONTHLY" || r.unit === "YEARLY") && !r.nth && !r.fromCompletion ? r.day : null;
  if (r.interval === 1 && !r.until && !r.count && !day && !r.fromCompletion && !(r.unit === "MONTHLY" && r.nth) && (days.length === 0 || weekdays)) return weekdays ? "WEEKDAYS" : r.unit;
  return [
    r.unit,
    ...(r.interval !== 1 ? [`INTERVAL=${r.interval}`] : []),
    ...(r.unit === "WEEKLY" && days.length > 0 ? [`BYDAY=${days.map((d) => dayCodes[d]).join(",")}`] : []),
    ...(r.unit === "MONTHLY" && r.nth && days.length === 1 && !r.fromCompletion ? [`BYDAY=${r.nth}${dayCodes[days[0]!]}`] : []),
    ...(r.until ? [`UNTIL=${r.until}`] : []),
    ...(r.count && !r.until ? [`COUNT=${r.count}`] : []),
    ...(day ? [`DAY=${day}`] : []),
    ...(r.fromCompletion ? ["FROM=COMPLETION"] : []),
  ].join(";");
}

export interface TaskInput {
  title: string | null;
  notes: string | null;
  dueDate: string | null;
  important: boolean;
  completed: boolean;
  messageId?: string | null;
  category?: string | null;
  reminderAt?: string | null;
  recurrence?: TaskRecurrence | null;
  /** Omitted: the steps stay as they are. */
  steps?: TaskStep[];
  startDate?: string | null;
  status?: TaskStatus | null;
  percentComplete?: number;
}

export const taskKeys = { all: ["tasks"] as const, view: (v: TaskView) => ["tasks", v] as const };

export const tasksApi = {
  list: (view: TaskView) => api.get<TaskItem[]>(`/api/v1/tasks?view=${view}`),
  create: (t: TaskInput) => api.post<TaskItem>("/api/v1/tasks", t),
  update: (id: string, changes: Partial<TaskInput>) => api.patch<TaskItem>(`/api/v1/tasks/${id}`, changes),
  remove: (id: string) => api.delete<boolean>(`/api/v1/tasks/${id}`),
  assign: (id: string, email: string) => api.post<TaskItem>(`/api/v1/tasks/${id}/assign`, { email }),
  fromMessage: (messageId: string) =>
    api.post<TaskItem>("/api/v1/tasks", { title: null, notes: null, dueDate: null, important: false, completed: false, messageId }),
};

/**
 * The fields that differ from the task as it was opened. Only these are sent: with the whole task sent back, a page opened long ago
 * undid what was changed elsewhere (BUG-546).
 */
export function changesOf(t: TaskItem, next: Partial<TaskInput>): Partial<TaskInput> {
  const was: Partial<TaskInput> = {
    title: t.title, notes: t.notes, dueDate: t.dueDate, important: t.important, completed: t.completedAt !== null, category: t.category ?? null, reminderAt: t.reminderAt ?? null,
    recurrence: t.recurrence ?? null, startDate: t.startDate ?? null, status: t.completedAt ? "COMPLETED" : t.status ?? "NOT_STARTED", percentComplete: t.completedAt ? 100 : t.percentComplete ?? 0,
  };
  const same = (key: string, a: unknown, b: unknown) =>
    (a ?? null) === (b ?? null) || (key === "reminderAt" && !!a && !!b && Date.parse(String(a)) === Date.parse(String(b)));
  return Object.fromEntries(Object.entries(next).filter(([key, value]) => key === "steps" || !same(key, was[key as keyof TaskInput], value)));
}

/** "overdue", "today", "soon" (within 7 days) or "later", by calendar date in the user's zone. */
export function dueState(due: string, today: string): "overdue" | "today" | "soon" | "later" {
  if (due < today) return "overdue";
  if (due === today) return "today";
  const days = (Date.parse(due + "T00:00:00Z") - Date.parse(today + "T00:00:00Z")) / 86_400_000;
  return days <= 7 ? "soon" : "later";
}

export type FollowUp = "today" | "tomorrow" | "thisWeek" | "nextWeek" | "noDate";

/**
 * Due date of an Outlook follow-up flag, from today's date (YYYY-MM-DD, user's zone): this week and next week end
 * on Friday (the last working day); a flag set after Friday for "this week" is due today.
 */
export function followUpDue(kind: FollowUp, today: string): string | null {
  const d = new Date(today + "T00:00:00Z");
  const add = (days: number) => new Date(d.getTime() + days * 86_400_000).toISOString().slice(0, 10);
  const toFriday = (5 - d.getUTCDay() + 7) % 7; // 0 on Friday
  switch (kind) {
    case "today": return today;
    case "tomorrow": return add(1);
    case "thisWeek": return d.getUTCDay() === 6 || d.getUTCDay() === 0 ? today : add(toFriday);
    case "nextWeek": return add((d.getUTCDay() === 6 ? 6 : d.getUTCDay() === 0 ? 5 : toFriday + 7));
    default: return null;
  }
}

/** Open tasks whose reminder time has come (within the last day) and that were not shown yet. */
export function dueTaskReminders(tasks: TaskItem[], now: number, shown: ReadonlySet<string>): TaskItem[] {
  return tasks
    .filter((t) => t.reminderAt && !t.completedAt && Date.parse(t.reminderAt) <= now && Date.parse(t.reminderAt) > now - 86_400_000 && !shown.has(taskReminderKey(t)))
    .sort((a, b) => a.reminderAt!.localeCompare(b.reminderAt!));
}

export const taskReminderKey = (t: { id: string; reminderAt: string | null }) => `task|${t.id}|${t.reminderAt}`;

/** Outlook "Custom" follow-up: a due date and/or a reminder; a reminder must be in the future (exported for tests). */
export function customFollowUp(due: string | null, remindIso: string | null, now: number): { dueDate: string | null; reminderAt: string | null } | null {
  if (remindIso && Date.parse(remindIso) <= now) return null;
  return { dueDate: due, reminderAt: remindIso };
}
