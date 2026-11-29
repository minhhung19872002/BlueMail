import { useState } from "react";
import { App, Button, Checkbox, DatePicker, Drawer, Empty, Form, Input, InputNumber, Modal, Radio, Segmented, Select, Space, Spin, Tag, Tooltip, Typography } from "antd";
import { BellOutlined, CalendarOutlined, CloseOutlined, DeleteOutlined, MailOutlined, OrderedListOutlined, PlusOutlined, RetweetOutlined, StarFilled, StarOutlined, UserOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { useNavigate } from "react-router-dom";
import dayjs from "dayjs";
import { ApiError } from "../../api/client";
import { useUserFormat } from "../../session";
import { dueState, formatRepeat, inputOf, parseRepeat, stepsLabel, taskKeys, tasksApi, taskRecurrences, type RepeatRule, type RepeatUnit, type TaskItem, type TaskRecurrence, type TaskStep, type TaskView } from "./tasksApi";
import { act, listConversations, mailKeys } from "../mail/mailApi";
import { eventColors } from "../calendar/calendarView";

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
  const [open, setOpen] = useState<TaskItem | null>(null);
  const list = useQuery({ queryKey: taskKeys.view(view as TaskView), queryFn: () => tasksApi.list(view as TaskView), enabled: view !== "flagged" });
  const today = new Intl.DateTimeFormat("en-CA", { timeZone: fmt.timeZone }).format(new Date());
  const fail = (e: unknown) => message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
  const refresh = () => qc.invalidateQueries({ queryKey: taskKeys.all });

  const add = async () => {
    const value = title.trim();
    if (!value) return;
    try {
      await tasksApi.create({ title: value, notes: null, dueDate: view === "planned" ? today : null, important: view === "important", completed: false });
      setTitle("");
      await refresh();
    } catch (e) {
      fail(e);
    }
  };
  const change = async (task: TaskItem, patch: Parameters<typeof inputOf>[1]) => {
    try {
      await tasksApi.update(task.id, inputOf(task, patch));
      await refresh();
    } catch (e) {
      fail(e);
    }
  };
  const dueLabel = (d: string) => new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", weekday: "short", day: "numeric", month: "short" }).format(new Date(d + "T00:00:00Z"));

  return (
    <section className="bm-tasks" aria-labelledby="tasks-title">
      <Typography.Title level={4} id="tasks-title">{t("tasks.title")}</Typography.Title>
      <Segmented value={view} onChange={(v) => setView(v as TaskView | "flagged")} aria-label={t("tasks.lists")} className="bm-tasks-views"
        options={(["my", "important", "planned", "flagged", "completed"] as const).map((v) => ({ value: v, label: t(`tasks.views.${v}`) }))} />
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
                    {stepsLabel(task.steps) && <Tag icon={<OrderedListOutlined />} aria-label={t("tasks.steps.progress", { done: task.steps.filter((x) => x.done).length, total: task.steps.length })}>{stepsLabel(task.steps)}</Tag>}
                    {task.reminderAt && !task.completedAt && <Tag icon={<BellOutlined />}>{dayjs(task.reminderAt).format("YYYY-MM-DD HH:mm")}</Tag>}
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
  const [assigning, setAssigning] = useState(false);
  const [assignee, setAssignee] = useState("");
  const [form] = Form.useForm<{ title: string; notes?: string; due: dayjs.Dayjs | null; category: string | null; remind: dayjs.Dayjs | null; repeat: TaskRecurrence | null }>();
  const save = async (v: { title: string; notes?: string; due: dayjs.Dayjs | null; category: string | null; remind: dayjs.Dayjs | null; repeat: TaskRecurrence | null }) => {
    try {
      await tasksApi.update(task.id, inputOf(task, { title: v.title.trim(), notes: v.notes?.trim() || null, dueDate: v.due ? v.due.format("YYYY-MM-DD") : null, category: v.category ?? null,
        reminderAt: v.remind ? v.remind.toISOString() : null, recurrence: v.repeat ?? null }));
      onSaved();
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
    }
  };
  const remove = () => modal.confirm({
    title: t("tasks.deleteTitle", { title: task.title }), okButtonProps: { danger: true },
    onOk: () => tasksApi.remove(task.id).then(onSaved, (e) => message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"))),
  });
  return (
    <Drawer open title={t("tasks.details")} onClose={onClose} width={420} extra={
      <Space>
        <Button danger icon={<DeleteOutlined />} onClick={remove} aria-label={t("tasks.delete")} />
        <Button type="primary" onClick={() => form.submit()}>{t("tasks.save")}</Button>
      </Space>
    }>
      <Form form={form} layout="vertical" onFinish={(v) => void save(v)} requiredMark={false}
        initialValues={{ title: task.title, notes: task.notes ?? undefined, due: task.dueDate ? dayjs(task.dueDate) : null, category: task.category, remind: task.reminderAt ? dayjs(task.reminderAt) : null, repeat: task.recurrence }}>
        <Form.Item name="title" label={t("tasks.fields.title")} rules={[{ required: true, whitespace: true, message: t("tasks.fields.titleRequired") }, { max: 500 }]}>
          <Input dir="auto" />
        </Form.Item>
        <TaskStepsEditor task={task} />
        <Form.Item name="due" label={t("tasks.fields.due")}><DatePicker format="YYYY-MM-DD" /></Form.Item>
        <Form.Item name="repeat" label={t("tasks.fields.repeat")} dependencies={["due"]} rules={[({ getFieldValue }) => ({
          // A repeating task needs a due date (the server says so too).
          validator: (_, v) => (v && !getFieldValue("due") ? Promise.reject(new Error(t("tasks.repeatNeedsDue"))) : Promise.resolve()),
        })]}>
          <RepeatSelect />
        </Form.Item>
        <Form.Item name="remind" label={t("tasks.fields.remind")}><DatePicker showTime={{ format: "HH:mm", minuteStep: 5 }} format="YYYY-MM-DD HH:mm" /></Form.Item>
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
        <Modal open title={t("tasks.assign")} onCancel={() => setAssigning(false)} okButtonProps={{ disabled: !assignee.trim() }}
          onOk={async () => {
            try {
              await tasksApi.assign(task.id, assignee.trim());
              message.success(t("tasks.assignedTo", { name: assignee.trim() }));
              setAssigning(false);
              onSaved();
            } catch (e) {
              message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
            }
          }}>
          <Typography.Paragraph type="secondary">{t("tasks.assignHelp")}</Typography.Paragraph>
          <Input autoFocus type="email" value={assignee} onChange={(e) => setAssignee(e.target.value)} placeholder={t("tasks.assignEmail")} aria-label={t("tasks.assignEmail")} maxLength={320} />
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
  const list = useQuery({ queryKey: [...mailKeys.lists, "flagged-tasks"], queryFn: () => listConversations({ labelId: null, q: "is:starred" }, null, 100) });
  const done = (threadId: string) =>
    act({ action: "unstar", threadIds: [threadId] }).then(() => qc.invalidateQueries({ queryKey: mailKeys.lists }), () => message.error(t("errors.actionFailed")));
  if (list.isPending) return <Spin />;
  const items = list.data?.items ?? [];
  if (items.length === 0) return <Empty description={t("tasks.empty.flagged")} />;
  return (
    <ul className="bm-task-list">
      {items.map((c) => (
        <li key={c.threadId} className="bm-task">
          <Checkbox aria-label={t("tasks.markDone", { title: c.subject ?? "" })} onChange={() => void done(c.threadId)} />
          <button type="button" className="bm-task-main" onClick={() => onOpen(c.threadId)}>
            <span className="bm-task-title" dir="auto">{c.subject || t("mail.noSubject")}</span>
            <span className="bm-task-meta"><span><MailOutlined /> {c.participants.map((p) => p.name || p.address).join(", ")}</span></span>
          </button>
        </li>
      ))}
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
  const store = async (next: TaskStep[]) => {
    setSteps(next);
    try {
      const saved = await tasksApi.update(task.id, inputOf(task, { steps: next }));
      setSteps(saved.steps);
      void qc.invalidateQueries({ queryKey: taskKeys.all });
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
    }
  };
  const add = () => {
    const title = text.trim();
    if (!title || steps.length >= 50) return;
    setText("");
    void store([...steps, { id: "", title, done: false }]);
  };
  return (
    <section className="bm-task-steps" aria-label={t("tasks.steps.title")}>
      <ul>
        {steps.map((s, i) => (
          <li key={s.id || i}>
            <Checkbox checked={s.done} aria-label={t("tasks.steps.done", { title: s.title })}
              onChange={(e) => void store(steps.map((x, j) => (j === i ? { ...x, done: e.target.checked } : x)))} />
            <Input variant="borderless" defaultValue={s.title} maxLength={255} className={s.done ? "bm-step-done" : undefined} aria-label={t("tasks.steps.name")}
              onBlur={(e) => { const v = e.target.value.trim(); if (v && v !== s.title) void store(steps.map((x, j) => (j === i ? { ...x, title: v } : x))); }} />
            <Button type="text" size="small" icon={<CloseOutlined />} aria-label={t("tasks.steps.remove", { title: s.title })}
              onClick={() => void store(steps.filter((_, j) => j !== i))} />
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

/** "Every 2 weeks on Mon, Fri until 2026-12-18", or the simple choice's name. */
function useRepeatLabel() {
  const { t, i18n } = useTranslation();
  return (text: string) => {
    if ((taskRecurrences as readonly string[]).includes(text)) return t(`tasks.repeat.${text}`);
    const r = parseRepeat(text);
    if (!r) return text;
    const day = (d: number) => new Intl.DateTimeFormat(i18n.language, { weekday: "short", timeZone: "UTC" }).format(new Date(Date.UTC(2026, 0, 4 + d)));
    return [
      t("tasks.repeat.every", { count: r.interval, unit: r.unit }),
      ...(r.unit === "MONTHLY" && r.nth && r.days[0] !== undefined ? [t("tasks.repeat.onNth", { ordinal: t(`tasks.repeat.nth.${r.nth < 0 ? "last" : r.nth}`), day: day(r.days[0]) })]
        : r.days.length > 0 ? [t("tasks.repeat.on", { days: r.days.map(day).join(", ") })] : []),
      ...(r.until ? [t("tasks.repeat.until", { date: r.until })] : []),
      ...(r.fromCompletion ? [t("tasks.repeat.afterDone")] : []),
      ...(r.count ? [t("tasks.repeat.timesLeft", { count: r.count })] : []),
    ].join(" ");
  };
}

/** Repeat field: the To Do choices plus Outlook's "Custom…" (every N days/weeks/months/years, week days, end by). */
function RepeatSelect({ value, onChange }: { value?: TaskRecurrence | null; onChange?: (v: TaskRecurrence | null) => void }) {
  const { t } = useTranslation();
  const label = useRepeatLabel();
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
      {editing && <RepeatEditor initial={editing} onCancel={() => setEditing(null)} onOk={(r) => { onChange?.(formatRepeat(r)); setEditing(null); }} />}
    </>
  );
}

function RepeatEditor({ initial, onOk, onCancel }: { initial: RepeatRule; onOk: (r: RepeatRule) => void; onCancel: () => void }) {
  const { t, i18n } = useTranslation();
  const [rule, setRule] = useState(initial);
  const day = (d: number) => new Intl.DateTimeFormat(i18n.language, { weekday: "short", timeZone: "UTC" }).format(new Date(Date.UTC(2026, 0, 4 + d)));
  return (
    <Modal open title={t("tasks.repeat.customTitle")} onCancel={onCancel} onOk={() => onOk(rule)} okText={t("tasks.save")} destroyOnHidden>
      <Space direction="vertical" className="bm-full">
        <Space wrap>
          <span>{t("tasks.repeat.everyLabel")}</span>
          <InputNumber min={1} max={99} precision={0} value={rule.interval} aria-label={t("tasks.repeat.interval")}
            onChange={(n) => setRule({ ...rule, interval: Math.min(99, Math.max(1, Number(n) || 1)) })} />
          <Select value={rule.unit} aria-label={t("tasks.repeat.unit")} className="bm-repeat-unit" onChange={(unit: RepeatUnit) => setRule({ ...rule, unit, nth: null, days: unit === "WEEKLY" && !rule.nth ? rule.days : [] })}
            options={(["DAILY", "WEEKLY", "MONTHLY", "YEARLY"] as RepeatUnit[]).map((u) => ({ value: u, label: t("tasks.repeat.units", { unit: u }) }))} />
        </Space>
        <Checkbox checked={!!rule.fromCompletion} onChange={(e) => setRule({ ...rule, fromCompletion: e.target.checked, days: e.target.checked ? [] : rule.days })}>
          {t("tasks.repeat.regenerate")}
        </Checkbox>
        {rule.unit === "MONTHLY" && !rule.fromCompletion && (
          // Outlook "The [second] [Monday] of every N months"; without it, the same day number as the due date.
          <Space wrap>
            <Checkbox checked={!!rule.nth} onChange={(e) => setRule({ ...rule, nth: e.target.checked ? 1 : null, days: e.target.checked ? [1] : [] })}>
              {t("tasks.repeat.byWeekday")}
            </Checkbox>
            {rule.nth && (
              <>
                <Select value={rule.nth} aria-label={t("tasks.repeat.which")} className="bm-repeat-unit" onChange={(nth: number) => setRule({ ...rule, nth })}
                  options={[1, 2, 3, 4, -1].map((n) => ({ value: n, label: t(`tasks.repeat.nth.${n < 0 ? "last" : n}`) }))} />
                <Select value={rule.days[0] ?? 1} aria-label={t("tasks.repeat.weekday")} className="bm-repeat-unit" onChange={(d: number) => setRule({ ...rule, days: [d] })}
                  options={[1, 2, 3, 4, 5, 6, 0].map((d) => ({ value: d, label: day(d) }))} />
              </>
            )}
          </Space>
        )}
        {rule.unit === "WEEKLY" && !rule.fromCompletion && (
          <Checkbox.Group value={rule.days} aria-label={t("tasks.repeat.days")} onChange={(v) => setRule({ ...rule, days: v as number[] })}
            options={[1, 2, 3, 4, 5, 6, 0].map((d) => ({ value: d, label: day(d) }))} />
        )}
        {/* Outlook "Range of recurrence": no end date, end by a date, or end after N occurrences. */}
        <Radio.Group value={rule.until ? "until" : rule.count ? "count" : "none"} aria-label={t("tasks.repeat.range")}
          onChange={(e) => setRule({ ...rule, until: e.target.value === "until" ? rule.until ?? dayjs().add(1, "month").format("YYYY-MM-DD") : null,
            count: e.target.value === "count" ? rule.count ?? 10 : null })}>
          <Space direction="vertical">
            <Radio value="none">{t("tasks.repeat.noEnd")}</Radio>
            <Space wrap>
              <Radio value="until">{t("tasks.repeat.endBy")}</Radio>
              <DatePicker format="YYYY-MM-DD" allowClear={false} value={rule.until ? dayjs(rule.until) : null} aria-label={t("tasks.repeat.endBy")}
                disabled={!rule.until} onChange={(d) => d && setRule({ ...rule, until: d.format("YYYY-MM-DD"), count: null })} />
            </Space>
            <Space wrap>
              <Radio value="count">{t("tasks.repeat.endAfter")}</Radio>
              <InputNumber min={1} max={999} precision={0} value={rule.count ?? null} disabled={!rule.count} aria-label={t("tasks.repeat.occurrences")}
                onChange={(n) => setRule({ ...rule, count: Math.min(999, Math.max(1, Number(n) || 1)), until: null })} />
              <span>{t("tasks.repeat.occurrences")}</span>
            </Space>
          </Space>
        </Radio.Group>
      </Space>
    </Modal>
  );
}

