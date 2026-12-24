import { describe, expect, it } from "vitest";
import { customFollowUp, dueState, dueTaskReminders, followUpDue, changesOf, taskReminderKey, type TaskItem, type TaskStep } from "./tasksApi";
import { formatRepeat, parseRepeat } from "./tasksApi";

describe("tasks", () => {
  it("classifies due dates by calendar day", () => {
    expect(dueState("2026-11-23", "2026-11-24")).toBe("overdue");
    expect(dueState("2026-11-24", "2026-11-24")).toBe("today");
    expect(dueState("2026-12-01", "2026-11-24")).toBe("soon");
    expect(dueState("2026-12-02", "2026-11-24")).toBe("later");
  });

  it("sends only what differs from the task as it was opened", () => {
    // BUG-546: the whole task was sent back, and an old page undid what was changed elsewhere.
    const t: TaskItem = { id: "1", title: "A", notes: "n", dueDate: "2026-12-01", important: true, completedAt: null, messageId: null, threadId: null, createdAt: "", category: "green", assignedTo: null, assignedBy: null, reminderAt: "2026-12-01T08:00:00+00:00", recurrence: "WEEKLY", steps: [{ id: "s1", title: "x", done: true }], startDate: "2026-11-28", status: null, percentComplete: 30 };
    const form = { title: "A", notes: "n", dueDate: "2026-12-01", category: "green", reminderAt: "2026-12-01T08:00:00.000Z", recurrence: "WEEKLY", startDate: "2026-11-28", status: "NOT_STARTED" as const, percentComplete: 30, completed: false };
    expect(changesOf(t, form)).toEqual({});
    expect(changesOf(t, { ...form, notes: null, dueDate: "2026-12-02" })).toEqual({ notes: null, dueDate: "2026-12-02" });
    expect(changesOf(t, { ...form, status: "COMPLETED", percentComplete: 100, completed: true })).toEqual({ status: "COMPLETED", percentComplete: 100, completed: true });
    const done: TaskItem = { ...t, completedAt: "2026-12-01T00:00:00Z", percentComplete: 100 };
    expect(changesOf(done, { completed: false })).toEqual({ completed: false });
  });
});

describe("follow-up flags", () => {
  it("dates them like Outlook", () => {
    // 2026-11-24 is a Tuesday.
    expect(followUpDue("today", "2026-11-24")).toBe("2026-11-24");
    expect(followUpDue("tomorrow", "2026-11-24")).toBe("2026-11-25");
    expect(followUpDue("thisWeek", "2026-11-24")).toBe("2026-11-27");
    expect(followUpDue("nextWeek", "2026-11-24")).toBe("2026-12-04");
    expect(followUpDue("thisWeek", "2026-11-27")).toBe("2026-11-27");
    expect(followUpDue("thisWeek", "2026-11-28")).toBe("2026-11-28");
    expect(followUpDue("nextWeek", "2026-11-28")).toBe("2026-12-04");
    expect(followUpDue("nextWeek", "2026-11-29")).toBe("2026-12-04");
    expect(followUpDue("noDate", "2026-11-24")).toBeNull();
  });
});

describe("task reminders", () => {
  const base = { id: "a", title: "A", notes: null, dueDate: null, important: false, completedAt: null, messageId: null, threadId: null, createdAt: "", recurrence: null, steps: [] as TaskStep[], startDate: null, status: null, percentComplete: 0,
    category: null, assignedTo: null, assignedBy: null } as const;
  it("are due once their time has come, for a day, unless done or shown", () => {
    const now = Date.parse("2026-12-01T10:00:00Z");
    const due = { ...base, reminderAt: "2026-12-01T09:59:00Z" };
    const later = { ...base, id: "b", reminderAt: "2026-12-01T10:01:00Z" };
    const old = { ...base, id: "c", reminderAt: "2026-11-29T09:00:00Z" };
    const done = { ...base, id: "d", reminderAt: "2026-12-01T09:00:00Z", completedAt: "2026-12-01T09:30:00Z" };
    expect(dueTaskReminders([later, due, old, done], now, new Set()).map((t) => t.id)).toEqual(["a"]);
    expect(dueTaskReminders([due], now, new Set([taskReminderKey(due)]))).toEqual([]);
  });
});

describe("custom follow-up", () => {
  const now = Date.parse("2026-11-29T08:00:00Z");
  it("keeps a due date and a future reminder, refuses a past reminder", () => {
    expect(customFollowUp("2026-12-01", "2026-11-30T02:00:00.000Z", now)).toEqual({ dueDate: "2026-12-01", reminderAt: "2026-11-30T02:00:00.000Z" });
    expect(customFollowUp(null, null, now)).toEqual({ dueDate: null, reminderAt: null });
    expect(customFollowUp("2026-12-01", "2026-11-29T07:00:00.000Z", now)).toBeNull();
  });
});

describe("task steps", () => {
  it("show progress only when there are steps", async () => {
    const { stepsLabel } = await import("./tasksApi");
    expect(stepsLabel([])).toBeNull();
    expect(stepsLabel([{ id: "a", title: "A", done: true }, { id: "b", title: "B", done: false }])).toBe("1/2");
  });
});

describe("task repeat rules", () => {
  it("keep one stored form, like the server", () => {
    expect(formatRepeat(parseRepeat("WEEKLY;UNTIL=2026-12-18;BYDAY=FR,MO;INTERVAL=2")!)).toBe("WEEKLY;INTERVAL=2;BYDAY=MO,FR;UNTIL=2026-12-18");
    expect(formatRepeat({ unit: "WEEKLY", interval: 1, days: [5, 4, 3, 2, 1], until: null })).toBe("WEEKDAYS");
    expect(formatRepeat({ unit: "DAILY", interval: 1, days: [], until: null })).toBe("DAILY");
    expect(formatRepeat({ unit: "MONTHLY", interval: 3, days: [1], until: null })).toBe("MONTHLY;INTERVAL=3");
    expect(parseRepeat("WEEKDAYS")).toEqual({ unit: "WEEKLY", interval: 1, days: [1, 2, 3, 4, 5], until: null });
    expect(parseRepeat("WEEKLY;BYDAY=SU,MO")!.days).toEqual([1, 0]);
    expect(formatRepeat(parseRepeat("WEEKLY;COUNT=5;INTERVAL=2")!)).toBe("WEEKLY;INTERVAL=2;COUNT=5");
    expect(parseRepeat("DAILY;COUNT=3;UNTIL=2027-01-01")).toBeNull();
    expect(formatRepeat({ unit: "WEEKLY", interval: 2, days: [1], until: null, fromCompletion: true })).toBe("WEEKLY;INTERVAL=2;FROM=COMPLETION");
    expect(parseRepeat("WEEKLY;BYDAY=MO;FROM=COMPLETION")).toBeNull();
    expect(formatRepeat(parseRepeat("MONTHLY;BYDAY=-1FR;INTERVAL=3")!)).toBe("MONTHLY;INTERVAL=3;BYDAY=-1FR");
    expect(formatRepeat({ unit: "MONTHLY", interval: 1, days: [1], until: null, nth: 2 })).toBe("MONTHLY;BYDAY=2MO");
    expect(parseRepeat("MONTHLY;BYDAY=5MO")).toBeNull();
    // BUG-675: the day a series returns to after February is kept through the editor.
    expect(formatRepeat(parseRepeat("MONTHLY;DAY=31;COUNT=3")!)).toBe("MONTHLY;COUNT=3;DAY=31");
    expect(formatRepeat({ ...parseRepeat("MONTHLY;DAY=31")!, unit: "WEEKLY" })).toBe("WEEKLY");
    expect(parseRepeat("WEEKLY;DAY=31")).toBeNull();
  });

  it("refuse what the server refuses", () => {
    for (const bad of ["HOURLY", "DAILY;BYDAY=MO", "WEEKLY;INTERVAL=0", "WEEKLY;INTERVAL=100", "WEEKLY;BYDAY=MO,MO", "WEEKLY;INTERVAL=2;INTERVAL=3", ""]) {
      expect(parseRepeat(bad)).toBeNull();
    }
  });
});
