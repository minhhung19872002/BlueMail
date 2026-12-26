import { useRef, useState } from "react";
import { App, Button, Checkbox, DatePicker, Drawer, Empty, Form, Grid, Input, InputNumber, Modal, Segmented, Select, Space, Spin, Tag, Tooltip, Typography } from "antd";
import { BellOutlined, CalendarOutlined, CloseOutlined, DeleteOutlined, MailOutlined, OrderedListOutlined, PlusOutlined, RetweetOutlined, StarFilled, StarOutlined, UserOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { useNavigate } from "react-router-dom";
import dayjs from "dayjs";
import { fromPicker, toPicker } from "../../picker";
import { ApiError } from "../../api/client";
import { dateTime } from "../../format";
import { usePickerFormats, useUserFormat } from "../../session";
import { dueState, formatRepeat, changesOf, parseRepeat, stepsLabel, taskKeys, tasksApi, taskRecurrences, type RepeatRule, type TaskItem, type TaskRecurrence, type TaskStep, type TaskView, type TaskStatus, taskStatuses } from "./tasksApi";
import { RepeatEditor, useRepeatLabel } from "./RepeatEditor";
import { act, listConversations, mailKeys } from "../mail/mailApi";
import { eventColors } from "../calendar/calendarView";
import { formRefused, useOnce } from "../../useOnce";
import { focusField } from "../../dialogFocus";

/** To-dos like Outlook / Microsoft To Do: smart lists, quick add, important, due dates, tasks made from messages. */
export function TasksPage() {
  const { t } = useTranslation();
  const repeatLabel = useRepeatLabel();
  const fmt = useUserFormat();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const navigate = useNavigate();
  const [view, setView] = useState<TaskView | "flagged">("my");
  const [title, setTitle] = useState("");
  // Microsoft To Do: the lists stand beside the tasks where there is room.
  const side = Grid.useBreakpoint().lg === true;
  const [open, setOpen] = useState<TaskItem | null>(null);
  const list = useQuery({ queryKey: taskKeys.view(view as TaskView), queryFn: () => tasksApi.list(view as TaskView), enabled: view !== "flagged" });
  const today = new Intl.DateTimeFormat("en-CA", { timeZone: fmt.timeZone }).format(new Date());
  const fail = (e: unknown) => void message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
  const refresh = () => qc.invalidateQueries({ queryKey: taskKeys.all });

  const add = async () => {
    const value = title.trim();
    if (!value) return;
    setTitle(""); // at once: a second Enter before the answer added it again (BUG-632)
    try {
      await tasksApi.create({ title: value, notes: null, dueDate: view === "planned" ? today : null, important: view === "important", completed: false });
      await refresh();
    } catch (e) {
      setTitle((now) => now || value);
      fail(e);
    }
  };
  const change = async (task: TaskItem, patch: Parameters<typeof tasksApi.update>[1]) => {
    try {
      await tasksApi.update(task.id, patch);
      await refresh();
    } catch (e) {
      fail(e);
    }
  };
  const dueLabel = (d: string) => new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", weekday: "short", day: "numeric", month: "short" }).format(new Date(d + "T00:00:00Z"));

  return (
    <section className={side ? "bm-tasks bm-tasks-side" : "bm-tasks"} aria-labelledby="tasks-title">
      <Typography.Title level={4} id="tasks-title">{t("tasks.title")}</Typography.Title>
      <Segmented vertical={side} value={view} onChange={(v) => setView(v as TaskView | "flagged")} aria-label={t("tasks.lists")} className="bm-tasks-views"
        options={(["my", "important", "planned", "flagged", "completed"] as const).map((v) => ({ value: v, label: t(`tasks.views.${v}`) }))} />
      <div className="bm-tasks-main">
      {view === "flagged" ? <FlaggedMail onOpen={(threadId) => navigate(`/mail/starred?t=${threadId}`)} /> : <>
      {view !== "completed" && (
        <Space.Compact className="bm-tasks-add">
          <Input value={title} onChange={(e) => setTitle(e.target.value)} onPressEnter={() => void add()} placeholder={t("tasks.addPlaceholder")}
            aria-label={t("tasks.addPlaceholder")} maxLength={500} dir="auto" prefix={<PlusOutlined />} />
          <Button type="primary" onClick={() => void add()} disabled={!title.trim()}>{t("tasks.add")}</Button>
        </Space.Compact>
      )}
      {list.isPending ? <Spin /> : (list.data ?? []).length === 0 ? <Empty description={t(`tasks.empty.${view}`)} /> : (
        <ul className="bm-task-list">
          {(list.data ?? []).map((task) => {
            const due = task.dueDate ? dueState(task.dueDate, today) : null;
            return (
              <li key={task.id} className={"bm-task" + (task.completedAt ? " bm-task-done" : "")}>
                <Checkbox checked={task.completedAt !== null} aria-label={t(task.completedAt ? "tasks.markOpen" : "tasks.markDone", { title: task.title })}
                  onChange={(e) => void change(task, { completed: e.target.checked })} />
                {task.category && <span className="bm-cal-swatch" style={{ background: eventColors[task.category] }} aria-label={t(`calendar.colors.${task.category}`)} />}
                <button type="button" className="bm-task-main" onClick={() => setOpen(task)}>
                  <span className="bm-task-title" dir="auto">{task.title}</span>
                  <span className="bm-task-meta">
                    {task.threadId && <span><MailOutlined /> {t("tasks.fromMail")}</span>}
                    {task.assignedTo && <Tag icon={<UserOutlined />}>{t("tasks.assignedTo", { name: task.assignedTo })}</Tag>}
                    {task.assignedBy && <Tag icon={<UserOutlined />} color="purple">{t("tasks.assignedBy", { name: task.assignedBy })}</Tag>}
                    {task.dueDate && (
                      <Tag color={due === "overdue" ? "red" : due === "today" ? "blue" : undefined} icon={<CalendarOutlined />}>
                        {due === "today" ? t("tasks.today") : dueLabel(task.dueDate)}
                      </Tag>
                    )}
                    {task.recurrence && <Tag icon={<RetweetOutlined />}>{repeatLabel(task.recurrence)}</Tag>}
                    {!task.completedAt && task.status && task.status !== "NOT_STARTED" && <Tag color="processing">{t(`tasks.status.${task.status}`)}{task.percentComplete ? ` · ${task.percentComplete}%` : ""}</Tag>}
                    {stepsLabel(task.steps) && <Tag icon={<OrderedListOutlined />} aria-label={t("tasks.steps.progress", { done: task.steps.filter((x) => x.done).length, total: task.steps.length })}>{stepsLabel(task.steps)}</Tag>}
                    {task.reminderAt && !task.completedAt && <Tag icon={<BellOutlined />}>{dateTime(task.reminderAt, fmt)}</Tag>}
                    {task.notes && <span className="bm-muted">{t("tasks.hasNotes")}</span>}
                  </span>
                </button>
                <Tooltip title={t(task.important ? "tasks.unimportant" : "tasks.important")}>
                  <Button type="text" aria-pressed={task.important} aria-label={t(task.important ? "tasks.unimportant" : "tasks.important")}
                    icon={task.important ? <StarFilled className="bm-star-on" /> : <StarOutlined />} onClick={() => void change(task, { important: !task.important })} />
                </Tooltip>
              </li>
            );
          })}
        </ul>
      )}
      </>}
      </div>
      {open && (
        <TaskDrawer task={open} onClose={() => setOpen(null)} onSaved={() => { setOpen(null); void refresh(); }}
          onOpenMail={(threadId) => navigate(`/mail/all?t=${threadId}`)} />
      )}
    </section>
  );
}

function TaskDrawer({ task, onClose, onSaved, onOpenMail }: { task: TaskItem; onClose: () => void; onSaved: () => void; onOpenMail: (threadId: string) => void }) {
  const { t } = useTranslation();
  const { message, modal } = App.useApp();
  const tz = useUserFormat().timeZone;
  const dates = usePickerFormats();
  const [assigning, setAssigning] = useState(false);
  const [busy, once] = useOnce();
  const [assignee, setAssignee] = useState("");
  const [form] = Form.useForm<{ title: string; notes?: string; due: dayjs.Dayjs | null; category: string | null; remind: dayjs.Dayjs | null; repeat: TaskRecurrence | null; start: dayjs.Dayjs | null; status: TaskStatus; percent: number | null }>();
  const typed = (v: { title: string; notes?: string; due: dayjs.Dayjs | null; category: string | null; remind: dayjs.Dayjs | null; repeat: TaskRecurrence | null; start: dayjs.Dayjs | null; status: TaskStatus; percent: number | null }) =>
    changesOf(task, { title: v.title.trim(), notes: v.notes?.trim() || null, dueDate: v.due ? v.due.format("YYYY-MM-DD") : null, category: v.category ?? null,
        reminderAt: v.remind ? fromPicker(v.remind, tz).toISOString() : null, recurrence: v.repeat ?? null, startDate: v.start ? v.start.format("YYYY-MM-DD") : null,
        status: v.status, percentComplete: v.status === "COMPLETED" ? 100 : v.percent ?? 0, completed: v.status === "COMPLETED" || v.percent === 100 });
  const save = async (v: Parameters<typeof typed>[0]) => {
    try {
      await tasksApi.update(task.id, typed(v));
      onSaved();
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
    }
  };
  const remove = () => modal.confirm({
    title: t("tasks.deleteTitle", { title: task.title }), okButtonProps: { danger: true },
    onOk: () => tasksApi.remove(task.id).then(onSaved, (e) => void message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"))),
  });
  return (
    <Drawer open title={t("tasks.details")} onClose={onClose} width={420} extra={
      <Space>
        <Button danger icon={<DeleteOutlined />} onClick={remove} aria-label={t("tasks.delete")} />
        <Button type="primary" onClick={() => form.submit()}>{t("tasks.save")}</Button>
      </Space>
    }>
      <Form form={form} layout="vertical" onFinish={(v) => void save(v)} requiredMark={false}
        initialValues={{ title: task.title, notes: task.notes ?? undefined, due: task.dueDate ? dayjs(task.dueDate) : null, category: task.category, remind: task.reminderAt ? toPicker(task.reminderAt, tz) : null, repeat: task.recurrence,
          start: task.startDate ? dayjs(task.startDate) : null, status: task.completedAt ? "COMPLETED" : task.status ?? "NOT_STARTED", percent: task.completedAt ? 100 : task.percentComplete ?? 0 }}>
        <Form.Item name="title" label={t("tasks.fields.title")} rules={[{ required: true, whitespace: true, message: t("tasks.fields.titleRequired") }, { max: 500 }]}>
          <Input dir="auto" />
        </Form.Item>
        <TaskStepsEditor task={task} />
        {/* Outlook task details: start date, status, % complete. */}
        <Space wrap>
          <Form.Item name="start" label={t("tasks.fields.start")} dependencies={["due"]} rules={[({ getFieldValue }) => ({
            validator: (_, v: dayjs.Dayjs | null) => (v && getFieldValue("due") && v.isAfter(getFieldValue("due"), "day") ? Promise.reject(new Error(t("tasks.startAfterDue"))) : Promise.resolve()),
          })]}><DatePicker format={dates.date} /></Form.Item>
          <Form.Item name="due" label={t("tasks.fields.due")}><DatePicker format={dates.date} /></Form.Item>
        </Space>
        <Space wrap>
          <Form.Item name="status" label={t("tasks.fields.status")}>
            <Select className="bm-repeat-unit" popupMatchSelectWidth={false} options={taskStatuses.map((s) => ({ value: s, label: t(`tasks.status.${s}`) }))}
              onChange={(s: TaskStatus) => { if (s === "COMPLETED") form.setFieldValue("percent", 100); else if (form.getFieldValue("percent") === 100) form.setFieldValue("percent", 0); }} />
          </Form.Item>
          <Form.Item name="percent" label={t("tasks.fields.percent")}>
            <InputNumber min={0} max={100} step={25} precision={0} addonAfter="%"
              onChange={(n) => { if (n === 100) form.setFieldValue("status", "COMPLETED"); else if (form.getFieldValue("status") === "COMPLETED") form.setFieldValue("status", "IN_PROGRESS"); }} />
          </Form.Item>
        </Space>
        <Form.Item name="repeat" label={t("tasks.fields.repeat")} dependencies={["due"]} rules={[({ getFieldValue }) => ({
          // A repeating task needs a due date (the server says so too).
          validator: (_, v) => (v && !getFieldValue("due") ? Promise.reject(new Error(t("tasks.repeatNeedsDue"))) : Promise.resolve()),
        })]}>
          <RepeatSelect />
        </Form.Item>
        <Form.Item name="remind" label={t("tasks.fields.remind")}><DatePicker showTime={{ format: dates.time, minuteStep: 5 }} format={dates.dateTime} /></Form.Item>
        <Form.Item name="category" label={t("tasks.fields.category")}>
          <Select allowClear placeholder={t("tasks.noCategory")} options={Object.entries(eventColors).map(([k, c]) => ({
            value: k, label: <span><span className="bm-cal-swatch" style={{ background: c }} aria-hidden /> {t(`calendar.colors.${k}`)}</span>,
          }))} />
        </Form.Item>
        <Form.Item name="notes" label={t("tasks.fields.notes")}><Input.TextArea rows={6} maxLength={8000} dir="auto" /></Form.Item>
      </Form>
      <Space wrap>
        {task.threadId && <Button icon={<MailOutlined />} onClick={() => onOpenMail(task.threadId!)}>{t("tasks.openMail")}</Button>}
        {!task.assignedTo && !task.assignedBy && !task.completedAt && <Button icon={<UserOutlined />} onClick={() => setAssigning(true)}>{t("tasks.assign")}</Button>}
      </Space>
      {task.assignedTo && <Typography.Paragraph type="secondary" className="bm-mt-8">{t("tasks.assignedNote", { name: task.assignedTo })}</Typography.Paragraph>}
      {assigning && (
        <Modal open title={t("tasks.assign")} onCancel={() => setAssigning(false)} afterOpenChange={focusField} okButtonProps={{ disabled: !assignee.trim() }}
          confirmLoading={busy} onOk={() => void once(async () => {
            try {
              // What was typed and not saved yet first: the colleague got the old title and date, and the drawer closed over the rest (BUG-633).
              const changes = typed(await form.validateFields());
              if (Object.keys(changes).length > 0) await tasksApi.update(task.id, changes);
              await tasksApi.assign(task.id, assignee.trim());
              message.success(t("tasks.assignedTo", { name: assignee.trim() }));
              setAssigning(false);
              onSaved();
            } catch (e) {
              if (formRefused(e)) setAssigning(false); // the field that is wrong is behind this dialog, and says why
              else message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
            }
          })}>
          <Typography.Paragraph type="secondary">{t("tasks.assignHelp")}</Typography.Paragraph>
          <Input type="email" value={assignee} onChange={(e) => setAssignee(e.target.value)} placeholder={t("tasks.assignEmail")} aria-label={t("tasks.assignEmail")} maxLength={320} />
        </Modal>
      )}
    </Drawer>
  );
}

/** Flagged (starred) messages, which Outlook lists in To Do; completing one removes the flag. */
function FlaggedMail({ onOpen }: { onOpen: (threadId: string) => void }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const navigate = useNavigate();
  const list = useQuery({ queryKey: [...mailKeys.lists, "flagged-tasks"], queryFn: () => listConversations({ labelId: null, q: "is:starred" }, null, 100) });
  const done = (threadId: string) =>
    act({ action: "unstar", threadIds: [threadId] }).then(() => qc.invalidateQueries({ queryKey: mailKeys.lists }), () => void message.error(t("errors.actionFailed")));
  if (list.isPending) return <Spin />;
  const items = list.data?.items ?? [];
  if (items.length === 0) return <Empty description={t("tasks.empty.flagged")} />;
  return (
    <ul className="bm-task-list">
      {items.map((c) => (
        <li key={c.threadId} className="bm-task">
          <Checkbox checked={false} aria-label={t("tasks.markDone", { title: c.subject ?? "" })} onChange={() => void done(c.threadId)} />
          <button type="button" className="bm-task-main" onClick={() => onOpen(c.threadId)}>
            <span className="bm-task-title" dir="auto">{c.subject || t("mail.noSubject")}</span>
            <span className="bm-task-meta"><span><MailOutlined /> {c.participants.map((p) => p.name || p.address).join(", ")}</span></span>
          </button>
        </li>
      ))}
      {list.data?.nextCursor && (
        <li className="bm-muted">{t("tasks.flaggedCut", { shown: items.length, total: list.data.total })} <Button type="link" size="small" onClick={() => navigate("/mail/starred")}>{t("tasks.flaggedAll")}</Button></li>
      )}
    </ul>
  );
}

/** To Do "Steps": tick, rename, remove and add steps; every change is saved at once. */
function TaskStepsEditor({ task }: { task: TaskItem }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const [steps, setSteps] = useState<TaskStep[]>(task.steps ?? []);
  const [text, setText] = useState("");
  // One save after the other, and an answer is shown only while nothing was changed since: the answer to the first tick took the second
  // one off the page, and the next change saved the list without it.
  const latest = useRef(steps);
  const kept = useRef(steps);
  const turn = useRef<Promise<unknown>>(Promise.resolve());
  const show = (next: TaskStep[]) => {
    latest.current = next;
    setSteps(next);
  };
  const store = (next: TaskStep[]) => {
    show(next);
    turn.current = turn.current.then(async () => {
      if (latest.current !== next) return; // the save after this one has it too
      try {
        kept.current = (await tasksApi.update(task.id, { steps: next })).steps;
        void qc.invalidateQueries({ queryKey: taskKeys.all });
        if (latest.current === next) show(kept.current);
      } catch (e) {
        if (latest.current !== next) return;
        show(kept.current);
        // A new step that was not saved goes back to the box it was typed in.
        const unsaved = next.filter((s) => !s.id).map((s) => s.title).join(", ");
        setText((now) => now || unsaved);
        message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
      }
    });
  };
  const add = () => {
    const title = text.trim();
    if (!title || steps.length >= 50) return;
    setText("");
    store([...steps, { id: "", title, done: false }]);
  };
  return (
    <section className="bm-task-steps" aria-label={t("tasks.steps.title")}>
      <ul>
        {steps.map((s, i) => (
          <li key={s.id || i}>
            <Checkbox checked={s.done} aria-label={t("tasks.steps.done", { title: s.title })}
              onChange={(e) => store(steps.map((x, j) => (j === i ? { ...x, done: e.target.checked } : x)))} />
            <Input variant="borderless" defaultValue={s.title} maxLength={255} className={s.done ? "bm-step-done" : undefined} aria-label={t("tasks.steps.name")}
              onBlur={(e) => { const v = e.target.value.trim(); if (v && v !== s.title) store(steps.map((x, j) => (j === i ? { ...x, title: v } : x))); }} />
            <Button type="text" size="small" icon={<CloseOutlined />} aria-label={t("tasks.steps.remove", { title: s.title })}
              onClick={() => store(steps.filter((_, j) => j !== i))} />
          </li>
        ))}
      </ul>
      {steps.length < 50 && (
        <Input prefix={<PlusOutlined />} value={text} maxLength={255} placeholder={t("tasks.steps.add")} aria-label={t("tasks.steps.add")}
          onChange={(e) => setText(e.target.value)} onPressEnter={add} onBlur={add} />
      )}
    </section>
  );
}

/** Repeat field: the To Do choices plus Outlook's "Custom…" (every N days/weeks/months/years, week days, end by). */
function RepeatSelect({ value, onChange }: { value?: TaskRecurrence | null; onChange?: (v: TaskRecurrence | null) => void }) {
  const { t } = useTranslation();
  const label = useRepeatLabel();
  const due = Form.useFormInstance().getFieldValue("due") as dayjs.Dayjs | null;
  const [editing, setEditing] = useState<RepeatRule | null>(null);
  const custom = value && !(taskRecurrences as readonly string[]).includes(value) ? value : null;
  return (
    <>
      <Select allowClear placeholder={t("tasks.repeat.none")} value={value ?? null} aria-label={t("tasks.fields.repeat")}
        onChange={(v?: string) => {
          if (v === "CUSTOM") setEditing(parseRepeat(value) ?? { unit: "WEEKLY", interval: 1, days: [], until: null });
          else onChange?.(v ?? null);
        }}
        options={[
          ...taskRecurrences.map((r) => ({ value: r, label: t(`tasks.repeat.${r}`) })),
          ...(custom ? [{ value: custom, label: label(custom) }] : []),
          { value: "CUSTOM", label: t("tasks.repeat.custom") },
        ]} />
      {editing && <RepeatEditor regenerate initial={editing} start={due?.format("YYYY-MM-DD")} onCancel={() => setEditing(null)} onOk={(r) => { onChange?.(formatRepeat(r)); setEditing(null); }} />}
    </>
  );
}
