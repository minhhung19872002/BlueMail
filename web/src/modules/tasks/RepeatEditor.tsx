import { useState } from "react";
import { Checkbox, DatePicker, InputNumber, Modal, Radio, Select, Space } from "antd";
import { useTranslation } from "react-i18next";
import dayjs from "dayjs";
import { date } from "../../format";
import { usePickerFormats, useUserFormat } from "../../session";
import { parseRepeat, taskRecurrences, type RepeatRule, type RepeatUnit } from "./tasksApi";

/** "Every 2 weeks on Mon, Fri until Dec 18, 2026", or the simple choice's name. */
export function useRepeatLabel() {
  const { t, i18n } = useTranslation();
  const fmt = useUserFormat();
  return (text: string) => {
    if ((taskRecurrences as readonly string[]).includes(text)) return t(`tasks.repeat.${text}`);
    const r = parseRepeat(text);
    if (!r) return text;
    const day = (d: number) => new Intl.DateTimeFormat(i18n.language, { weekday: "short", timeZone: "UTC" }).format(new Date(Date.UTC(2026, 0, 4 + d)));
    return [
      t("tasks.repeat.every", { count: r.interval, unit: r.unit }),
      ...(r.unit === "MONTHLY" && r.nth && r.days[0] !== undefined ? [t("tasks.repeat.onNth", { ordinal: t(`tasks.repeat.nth.${r.nth < 0 ? "last" : r.nth}`), day: day(r.days[0]) })]
        : r.days.length > 0 ? [t("tasks.repeat.on", { days: r.days.map(day).join(", ") })] : []),
      ...(r.until ? [t("tasks.repeat.until", { date: date(r.until, { ...fmt, timeZone: "UTC" }) })] : []),
      ...(r.fromCompletion ? [t("tasks.repeat.afterDone")] : []),
      ...(r.count ? [t("tasks.repeat.timesLeft", { count: r.count })] : []),
    ].join(" ");
  };
}

/** Outlook's recurrence dialog (tasks and appointments): every N units, week days or the Nth week day of the month, and the range. */
export function RepeatEditor({ initial, start, onOk, onCancel, regenerate = false }: {
  initial: RepeatRule;
  /** The day the event is on or the task is due (YYYY-MM-DD): "End by" begins a month after it. */
  start?: string;
  onOk: (r: RepeatRule) => void; onCancel: () => void; regenerate?: boolean;
}) {
  const { t, i18n } = useTranslation();
  const [rule, setRule] = useState(initial);
  const day = (d: number) => new Intl.DateTimeFormat(i18n.language, { weekday: "short", timeZone: "UTC" }).format(new Date(Date.UTC(2026, 0, 4 + d)));
  const dates = usePickerFormats();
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
        {regenerate && (
          // The week days stay (formatRepeat leaves them out): without the tick they are shown again, and must be saved as shown (BUG-760).
          <Checkbox checked={!!rule.fromCompletion} onChange={(e) => setRule({ ...rule, fromCompletion: e.target.checked })}>
            {t("tasks.repeat.regenerate")}
          </Checkbox>
        )}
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
          onChange={(e) => setRule({ ...rule, until: e.target.value === "until" ? rule.until ?? dayjs(start).add(1, "month").format("YYYY-MM-DD") : null,
            count: e.target.value === "count" ? rule.count ?? 10 : null })}>
          <Space direction="vertical">
            <Radio value="none">{t("tasks.repeat.noEnd")}</Radio>
            <Space wrap>
              <Radio value="until">{t("tasks.repeat.endBy")}</Radio>
              <DatePicker format={dates.date} allowClear={false} value={rule.until ? dayjs(rule.until) : null} aria-label={t("tasks.repeat.endBy")}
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
