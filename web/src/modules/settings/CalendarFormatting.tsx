import { useEffect, useState } from "react";
import { Button, Input, Select, Space, Switch, Typography } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { useTranslation } from "react-i18next";
import { eventColors } from "../calendar/calendarView";
import type { CalendarFormatField, CalendarFormatRule, MailSettings } from "./settingsApi";

const fields: CalendarFormatField[] = ["SUBJECT", "ORGANIZER", "LOCATION"];
const maxRules = 20;

/**
 * Outlook calendar "Conditional formatting": rules, applied in order, that show matching events in a colour. Text is
 * saved when the field loses focus; switches, lists and deletions at once.
 */
export function CalendarFormatting({ s, save }: { s: MailSettings; save: (p: Partial<MailSettings>) => void }) {
  const { t } = useTranslation();
  const [rules, setRules] = useState<CalendarFormatRule[]>(s.calendarFormatting);
  useEffect(() => setRules(s.calendarFormatting), [s.calendarFormatting]);
  const commit = (next: CalendarFormatRule[]) => {
    setRules(next);
    // A rule without text is kept on screen until it has some; the server drops it otherwise.
    save({ calendarFormatting: next.filter((r) => r.contains.trim().length > 0) });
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
            aria-label={t("settings.calendar.formatting.name")} onChange={(e) => patch(r.id, { name: e.target.value }, false)} onBlur={() => commit(rules)} />
          <Select size="small" style={{ minInlineSize: 130 }} value={r.field} aria-label={t("settings.calendar.formatting.field")}
            options={fields.map((f) => ({ value: f, label: t(`settings.calendar.formatting.fields.${f}`) }))}
            onChange={(field: CalendarFormatField) => patch(r.id, { field }, true)} />
          <Input size="small" style={{ inlineSize: 160 }} maxLength={100} value={r.contains} placeholder={t("settings.calendar.formatting.contains")}
            aria-label={t("settings.calendar.formatting.contains")} onChange={(e) => patch(r.id, { contains: e.target.value }, false)} onBlur={() => commit(rules)} />
          <Select size="small" style={{ minInlineSize: 120 }} value={r.color} aria-label={t("settings.calendar.formatting.color")}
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
