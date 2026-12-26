import { useEffect, useRef, useState } from "react";
import { Button, Input, Select, Space, Switch, Typography } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { useTranslation } from "react-i18next";
import { eventColors } from "../calendar/calendarView";
import type { CalendarFormatField, CalendarFormatRule, MailSettings, SettingsPatch } from "./settingsApi";

const fields: CalendarFormatField[] = ["SUBJECT", "ORGANIZER", "LOCATION"];
const maxRules = 20;

const same = (a: CalendarFormatRule, b: CalendarFormatRule) =>
  a.name === b.name && a.field === b.field && a.contains === b.contains && a.color === b.color && a.enabled === b.enabled;

/**
 * The rules on the screen when saved ones arrive: a rule changed here since the last answer (typed, being saved, or new without text)
 * stays as it is, the others are taken as saved. The answer to one field's save used to undo what was typed in the next (BUG-762).
 */
function merge(shown: CalendarFormatRule[], before: CalendarFormatRule[], saved: CalendarFormatRule[]): CalendarFormatRule[] {
  const find = (list: CalendarFormatRule[], id: string) => list.find((r) => r.id === id);
  const kept = shown.flatMap((r) => {
    const was = find(before, r.id);
    if (!was || !same(r, was)) return [r];
    const now = find(saved, r.id);
    return now ? [now] : [];
  });
  return [...kept, ...saved.filter((r) => !find(shown, r.id) && !find(before, r.id))];
}

/**
 * Outlook calendar "Conditional formatting": rules, applied in order, that show matching events in a colour. Text is
 * saved when the field loses focus; switches, lists and deletions at once.
 */
export function CalendarFormatting({ s, save }: { s: MailSettings; save: (p: SettingsPatch) => void }) {
  const { t } = useTranslation();
  const [rules, setRules] = useState<CalendarFormatRule[]>(s.calendarFormatting);
  const answered = useRef(s.calendarFormatting);
  useEffect(() => {
    const before = answered.current;
    answered.current = s.calendarFormatting;
    setRules((shown) => merge(shown, before, s.calendarFormatting));
  }, [s.calendarFormatting]);
  const commit = (next: CalendarFormatRule[]) => {
    setRules(next);
    const before = answered.current;
    const gone = rules.filter((r) => !next.some((x) => x.id === r.id)).map((r) => r.id);
    // Only what was changed here goes into the rules the server has now. A rule without text is kept on screen until it has some.
    save((now) => ({ calendarFormatting: merge(next, before, now.calendarFormatting.filter((r) => !gone.includes(r.id))).filter((r) => r.contains.trim().length > 0) }));
  };
  const leave = () => {
    const changed = rules.some((r) => {
      const was = answered.current.find((x) => x.id === r.id);
      return was ? !same(r, was) : r.contains.trim().length > 0;
    });
    if (changed) commit(rules);
  };
  const patch = (id: string, p: Partial<CalendarFormatRule>, now: boolean) => {
    const next = rules.map((r) => (r.id === id ? { ...r, ...p } : r));
    if (now) commit(next);
    else setRules(next);
  };
  const add = () => setRules([...rules, { id: crypto.randomUUID().replace(/-/g, ""), name: "", field: "SUBJECT", contains: "", color: "red", enabled: true }]);

  return (
    <div className="bm-cal-format" role="group" aria-label={t("settings.calendar.formatting.title")}>
      <Typography.Text strong>{t("settings.calendar.formatting.title")}</Typography.Text>
      <Typography.Paragraph type="secondary" className="bm-cal-format-help">{t("settings.calendar.formatting.help")}</Typography.Paragraph>
      {rules.map((r, i) => (
        <Space key={r.id} wrap className="bm-cal-format-rule" aria-label={t("settings.calendar.formatting.rule", { n: i + 1 })}>
          <Switch size="small" checked={r.enabled} aria-label={t("settings.calendar.formatting.enabled")} onChange={(enabled) => patch(r.id, { enabled }, true)} />
          <Input size="small" style={{ inlineSize: 140 }} maxLength={40} value={r.name} placeholder={t("settings.calendar.formatting.name")}
            aria-label={t("settings.calendar.formatting.name")} onChange={(e) => patch(r.id, { name: e.target.value }, false)} onBlur={leave} />
          <Select size="small" style={{ minInlineSize: 130 }} value={r.field} aria-label={t("settings.calendar.formatting.field")}
            options={fields.map((f) => ({ value: f, label: t(`settings.calendar.formatting.fields.${f}`) }))}
            onChange={(field: CalendarFormatField) => patch(r.id, { field }, true)} />
          <Input size="small" style={{ inlineSize: 160 }} maxLength={100} value={r.contains} placeholder={t("settings.calendar.formatting.contains")}
            aria-label={t("settings.calendar.formatting.contains")} onChange={(e) => patch(r.id, { contains: e.target.value }, false)} onBlur={leave} />
          <Select size="small" style={{ minInlineSize: 120 }} popupMatchSelectWidth={false} value={r.color} aria-label={t("settings.calendar.formatting.color")}
            options={Object.entries(eventColors).map(([k, c]) => ({
              value: k, label: <span><span className="bm-cal-swatch" style={{ background: c }} aria-hidden /> {t(`calendar.colors.${k}`)}</span>,
            }))}
            onChange={(color: string) => patch(r.id, { color }, true)} />
          <Button size="small" type="text" danger icon={<DeleteOutlined />} aria-label={t("settings.calendar.formatting.delete")}
            onClick={() => commit(rules.filter((x) => x.id !== r.id))} />
        </Space>
      ))}
      <div>
        <Button size="small" icon={<PlusOutlined />} disabled={rules.length >= maxRules} onClick={add}>{t("settings.calendar.formatting.add")}</Button>
      </div>
    </div>
  );
}
