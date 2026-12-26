import { useEffect, useState } from "react";
import { Alert, App, Button, Card, Checkbox, DatePicker, Input, Space, Switch, Typography } from "antd";
import { type Dayjs } from "dayjs";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { ApiError } from "../../api/client";
import { dayEnd, dayStart, toPicker } from "../../picker";
import { usePickerFormats, useUserFormat } from "../../session";
import { MailEditor } from "../compose/LazyMailEditor";
import { rulesApi, rulesKeys, type Vacation } from "./rulesApi";

/** Out-of-office reply (PROMPT 6.8, RFC 3834): sent once per sender every few days, never to lists or automatic mail. */
export function VacationPage() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const tz = useUserFormat().timeZone;
  const dates = usePickerFormats();
  const q = useQuery({ queryKey: rulesKeys.vacation, queryFn: rulesApi.vacation, refetchOnMount: "always" });
  const [v, setV] = useState<Vacation | null>(null);
  const [error, setError] = useState<string | null>(null);
  // Not from an older copy: saving would bring its text and dates back (BUG-665).
  useEffect(() => { if (q.data && !v && !q.isFetching) setV(q.data); }, [q.data, q.isFetching, v]);
  if (!v) return null;

  const save = async () => {
    setError(null);
    try {
      await rulesApi.saveVacation(v);
      await qc.invalidateQueries({ queryKey: rulesKeys.vacation });
      message.success(t("vacation.saved"));
    } catch (e) {
      setError(e instanceof ApiError ? e.title : t("errors.generic"));
    }
  };
  const day = (s: string | null) => (s ? toPicker(s, tz) : null);
  const iso = (d: Dayjs | null, endOfDay: boolean) => (d ? (endOfDay ? dayEnd : dayStart)(d, tz) : null);

  // Two options need both dates: left on without them they could be neither saved nor taken off (BUG-665).
  const setDates = (d: Partial<Vacation>) => {
    const next = { ...v, ...d };
    setV(next.startAt && next.endAt ? next : { ...next, blockCalendar: false, declineInvitations: false });
  };

  return (
    <section aria-labelledby="vacation-title" className="bm-settings-form">
      <Typography.Title level={4} id="vacation-title">{t("vacation.title")}</Typography.Title>
      <Space direction="vertical" className="bm-full">
        <Switch checked={v.enabled} onChange={(enabled) => setV({ ...v, enabled })} checkedChildren={t("vacation.on")} unCheckedChildren={t("vacation.off")}
          aria-label={t("vacation.title")} />
        <Space wrap>
          <Space><span>{t("vacation.from")}</span><DatePicker format={dates.date} value={day(v.startAt)} onChange={(d) => setDates({ startAt: iso(d, false) })} aria-label={t("vacation.from")} /></Space>
          <Space><span>{t("vacation.until")}</span><DatePicker format={dates.date} value={day(v.endAt)} onChange={(d) => setDates({ endAt: iso(d, true) })} aria-label={t("vacation.until")} /></Space>
        </Space>
        <Input value={v.subject} maxLength={500} placeholder={t("vacation.subject")} aria-label={t("vacation.subject")} onChange={(e) => setV({ ...v, subject: e.target.value })} />
        <Card size="small">
          <MailEditor initialHtml={v.html} onChange={(html) => setV((x) => (x ? { ...x, html } : x))} ariaLabel={t("vacation.message")} />
        </Card>
        <Checkbox checked={v.onlyContacts} onChange={(e) => setV({ ...v, onlyContacts: e.target.checked })}>{t("vacation.onlyContacts")}</Checkbox>
        <Checkbox checked={v.onlyOrganization} onChange={(e) => setV({ ...v, onlyOrganization: e.target.checked })}>{t("vacation.onlyOrganization")}</Checkbox>
        {/* Outlook "Outside my organization": a different message for people outside it. */}
        {!v.onlyOrganization && (
          <>
            <Checkbox checked={v.externalHtml != null} onChange={(e) => setV({ ...v, externalHtml: e.target.checked ? v.html : null })}>{t("vacation.outsideOwn")}</Checkbox>
            {v.externalHtml != null && (
              <Card size="small">
                <MailEditor initialHtml={v.externalHtml} onChange={(html) => setV((x) => (x ? { ...x, externalHtml: html } : x))} ariaLabel={t("vacation.outsideMessage")} />
              </Card>
            )}
          </>
        )}
        {/* Outlook "Block my calendar for this period". */}
        <Checkbox checked={!!v.blockCalendar} disabled={!v.startAt || !v.endAt} onChange={(e) => setV({ ...v, blockCalendar: e.target.checked })}>
          {t("vacation.blockCalendar")}
        </Checkbox>
        <Checkbox checked={!!v.declineInvitations} disabled={!v.startAt || !v.endAt} onChange={(e) => setV({ ...v, declineInvitations: e.target.checked })}>
          {t("vacation.declineInvitations")}
        </Checkbox>
        <Typography.Text type="secondary">{t("vacation.rules")}</Typography.Text>
        {error && <Alert type="error" showIcon message={error} />}
        <Button type="primary" onClick={() => void save()}>{t("vacation.save")}</Button>
      </Space>
    </section>
  );
}
