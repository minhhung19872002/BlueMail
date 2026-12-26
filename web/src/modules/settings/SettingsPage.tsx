import { useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { Grid, Alert, App, Button, Checkbox, Descriptions, Form, Input, InputNumber, List, Progress, Radio, Select, Space, Switch, Tabs, Typography } from "antd";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { api, ApiError } from "../../api/client";
import type { Labels, LabelSummary, Me } from "../../api/types";
import { config } from "../../config";
import { bytes } from "../../format";
import { useMe, useUserFormat } from "../../session";
import { matchesTimeZone, timeZoneOptions } from "../../timeZones";
import { mailKeys } from "../mail/mailApi";
import { userLabels } from "../mail/labels";
import { composeApi } from "../compose/composeApi";
import { FiltersPage } from "./FiltersPage";
import { CalendarFormatting } from "./CalendarFormatting";
import { ForwardingPage } from "./ForwardingPage";
import { SignaturesPage } from "./SignaturesPage";
import { ImportExportSettings } from "./importExport";
import { MailAppsSettings } from "./AppPasswords";
import { EmailSecurity } from "./EmailSecurity";
import { OfflineSettings } from "../../offline/OfflineSettings";
import { hoverActionNames, settingsApi, useSaveSettings, useSettings, textSizes, withChange, type Category, type HoverAction, type MailSettings, type Profile, type SettingsPatch, type TextSize } from "./settingsApi";

/** Settings in tabs, as Gmail (PROMPT 6.11). */
export function SettingsPage() {
  const { t } = useTranslation();
  const [params, setParams] = useSearchParams();
  const tab = params.get("tab") ?? "general";
  // Outlook: the categories stand beside the options where there is room.
  const side = Grid.useBreakpoint().lg === true;
  return (
    <section aria-labelledby="settings-title">
      <Typography.Title level={4} id="settings-title">{t("settings.title")}</Typography.Title>
      <Tabs className="bm-settings-tabs" tabPosition={side ? "left" : "top"} activeKey={tab} onChange={(k) => setParams({ tab: k })} items={[
        { key: "general", label: t("settings.tabs.general"), children: <General /> },
        { key: "labels", label: t("settings.tabs.labels"), children: <LabelSettings /> },
        { key: "inbox", label: t("settings.tabs.inbox"), children: <InboxSettings /> },
        { key: "accounts", label: t("settings.tabs.accounts"), children: <Accounts /> },
        { key: "filters", label: t("settings.tabs.filters"), children: <FiltersPage /> },
        { key: "forwarding", label: t("settings.tabs.forwarding"), children: <ForwardingPage /> },
        { key: "templates", label: t("settings.tabs.templates"), children: <SignaturesPage /> },
        { key: "appearance", label: t("settings.tabs.appearance"), children: <Appearance /> },
        { key: "security", label: t("settings.tabs.security"), children: <EmailSecurity /> },
        { key: "import", label: t("settings.tabs.import"), children: <ImportExportSettings /> },
      ]} />
    </section>
  );
}

function useSaver() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const save = useSaveSettings();
  return (patch: SettingsPatch) => void save(patch).then(() => void message.success(t("settings.saved")), () => void message.error(t("errors.generic")));
}

const profileOf = (m: Me): Profile => ({ locale: m.locale, timeZone: m.timeZone, hourCycle: m.hourCycle, weekStart: m.weekStart });

function General() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const me = useMe();
  const qc = useQueryClient();
  const s = useSettings();
  const save = useSaver();
  const [changes, setChanges] = useState<Partial<Profile>>({});
  const profile = { ...profileOf(me), ...changes };
  const change = (c: Partial<Profile>) => setChanges((x) => ({ ...x, ...c }));
  if (!s) return null;
  const saveProfile = async () => {
    try {
      // The four are saved together: the others as they are now, not as they were when this page was opened.
      await settingsApi.saveProfile({ ...profileOf(await api.get<Me>("/api/v1/me")), ...changes });
      await qc.invalidateQueries({ queryKey: ["me"] });
      setChanges((x) => (x === changes ? {} : x));
      message.success(t("settings.saved"));
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.generic"));
    }
  };

  return (
    <Form layout="vertical" className="bm-settings-form">
      {/* The name is BlueID's (docs/13): shown here, changed in the BlueID portal. */}
      <Form.Item label={t("settings.name")} extra={<a href={`${config().blueIdPortal.replace(/\/$/, "")}/portal/`} target="_blank" rel="noopener noreferrer">{t("settings.nameInBlueId")}</a>}>
        <Input aria-label={t("settings.name")} value={me.displayName} readOnly />
      </Form.Item>
      <Form.Item label={t("settings.language")}>
        <Select aria-label={t("settings.language")} value={profile.locale ?? "en"} onChange={(locale: string) => change({ locale })}
          options={[{ value: "vi", label: "Tiếng Việt" }, { value: "en", label: "English" }]} />
      </Form.Item>
      <Form.Item label={t("settings.timeZone")}>
        <Select aria-label={t("settings.timeZone")} showSearch value={profile.timeZone ?? "UTC"} onChange={(timeZone: string) => change({ timeZone })}
          filterOption={matchesTimeZone} options={timeZoneOptions()} />
      </Form.Item>
      <Form.Item label={t("settings.clock")}>
        <Radio.Group aria-label={t("settings.clock")} value={profile.hourCycle ?? ""} onChange={(e) => change({ hourCycle: (e.target.value as "h12" | "h23" | "") || null })}>
          <Radio value="">{t("settings.clockAuto")}</Radio>
          <Radio value="h23">24h</Radio>
          <Radio value="h12">12h</Radio>
        </Radio.Group>
      </Form.Item>
      <Form.Item label={t("settings.weekStart")}>
        <Select aria-label={t("settings.weekStart")} value={profile.weekStart ?? 1} onChange={(weekStart: number) => change({ weekStart })}
          options={[1, 6, 0].map((d) => ({ value: d, label: t(`settings.weekday.${d}`) }))} />
      </Form.Item>
      <Button type="primary" onClick={() => void saveProfile()}>{t("settings.saveProfile")}</Button>

      <Typography.Title level={5} className="bm-settings-gap">{t("settings.mail")}</Typography.Title>
      <Form.Item label={t("settings.pageSize")}>
        <Select aria-label={t("settings.pageSize")} value={s.pageSize} onChange={(pageSize: 25 | 50 | 100) => save({ pageSize })} options={[25, 50, 100].map((n) => ({ value: n, label: String(n) }))} />
      </Form.Item>
      <Form.Item label={t("settings.undoSend")}>
        <Select aria-label={t("settings.undoSend")} value={s.undoSendSeconds} onChange={(undoSendSeconds: 5 | 10 | 20 | 30) => save({ undoSendSeconds })}
          options={[5, 10, 20, 30].map((n) => ({ value: n, label: t("compose.undoSeconds", { n }) }))} />
      </Form.Item>
      <Form.Item label={t("settings.defaultReply")}>
        <Radio.Group aria-label={t("settings.defaultReply")} value={s.defaultReply} onChange={(e) => save({ defaultReply: e.target.value as MailSettings["defaultReply"] })}>
          <Radio value="REPLY">{t("settings.reply")}</Radio>
          <Radio value="REPLY_ALL">{t("settings.replyAll")}</Radio>
        </Radio.Group>
      </Form.Item>
      <Form.Item label={t("settings.readAsPlainText")}>
        <Switch checked={s.readAsPlainText} onChange={(readAsPlainText) => save({ readAsPlainText })} aria-label={t("settings.readAsPlainText")} />
      </Form.Item>
      <Form.Item label={t("settings.externalImages")}>
        <Radio.Group aria-label={t("settings.externalImages")} value={s.externalImages} onChange={(e) => save({ externalImages: e.target.value as MailSettings["externalImages"] })}>
          <Radio value="ASK">{t("settings.imagesAsk")}</Radio>
          <Radio value="ALWAYS">{t("settings.imagesAlways")}</Radio>
        </Radio.Group>
      </Form.Item>
      <Form.Item label={t("settings.readReceipts")}>
        <Radio.Group aria-label={t("settings.readReceipts")} value={s.readReceipts} onChange={(e) => save({ readReceipts: e.target.value as MailSettings["readReceipts"] })}>
          <Radio value="ASK">{t("settings.receipts.ASK")}</Radio>
          <Radio value="ALWAYS">{t("settings.receipts.ALWAYS")}</Radio>
          <Radio value="NEVER">{t("settings.receipts.NEVER")}</Radio>
        </Radio.Group>
      </Form.Item>
      <OfflineSettings />
      <div id="hover-actions">
      <Form.Item label={t("settings.hoverActions")} extra={t("settings.hoverActionsHint")}>
        <Checkbox.Group value={s.hoverActions} onChange={(v) => save((now) => ({ hoverActions: withChange(now.hoverActions, s.hoverActions, v as HoverAction[]).slice(0, 4) }))}
          options={hoverActionNames.map((a) => ({ value: a, label: t(`settings.hover.${a}`), disabled: !s.hoverActions.includes(a) && s.hoverActions.length >= 4 }))} />
      </Form.Item>
      </div>
      <Space direction="vertical">
        {/* Outlook "Compose messages in this format". */}
        <Radio.Group aria-label={t("settings.composeFormat.title")} value={s.composeFormat} onChange={(e) => save({ composeFormat: e.target.value as MailSettings["composeFormat"] })}>
          <Radio value="HTML">{t("settings.composeFormat.html")}</Radio>
          <Radio value="PLAIN">{t("settings.composeFormat.plain")}</Radio>
        </Radio.Group> <span>{t("settings.composeFormat.title")}</span>
        {/* Outlook "Message format": default font and size of new messages and replies. */}
        <Space wrap>
          <span>{t("settings.composeFont.title")}</span>
          <Select size="small" style={{ minInlineSize: 140 }} value={s.composeFontFamily} aria-label={t("settings.composeFont.family")}
            options={(["DEFAULT", "SANS", "SERIF", "MONO"] as const).map((v) => ({ value: v, label: t(`settings.composeFont.families.${v}`) }))}
            onChange={(composeFontFamily: MailSettings["composeFontFamily"]) => save({ composeFontFamily })} />
          <Select size="small" style={{ minInlineSize: 120 }} value={s.composeFontSize} aria-label={t("settings.composeFont.size")}
            options={(["DEFAULT", "SMALL", "LARGE", "HUGE"] as const).map((v) => ({ value: v, label: t(`settings.composeFont.sizes.${v}`) }))}
            onChange={(composeFontSize: MailSettings["composeFontSize"]) => save({ composeFontSize })} />
        </Space>
        {/* Outlook "Preview links in email". */}
        <Checkbox checked={s.linkPreview} onChange={(e) => save({ linkPreview: e.target.checked })}>{t("settings.linkPreview")}</Checkbox>
        <br />
        {/* Outlook "AutoArchive": old read mail leaves the Inbox by itself. */}
        <Select size="small" style={{ minInlineSize: 220 }} value={s.autoArchiveDays ?? 0} aria-label={t("settings.autoArchive.title")}
          options={[0, 7, 30, 90, 180, 365].map((d) => ({ value: d, label: d === 0 ? t("settings.autoArchive.off") : t("settings.autoArchive.after", { count: d }) }))}
          onChange={(d: number) => save({ autoArchiveDays: d === 0 ? null : d })} /> <span>{t("settings.autoArchive.title")}</span>
        <br />
        <Switch aria-label={t("settings.conversationView")} checked={s.conversationView} onChange={(conversationView) => save({ conversationView })} /> <span>{t("settings.conversationView")}</span>
        <Typography.Text>{t("settings.conversationOrder")}</Typography.Text>
        <Radio.Group aria-label={t("settings.conversationOrder")} value={s.conversationOrder} onChange={(e) => save({ conversationOrder: e.target.value as MailSettings["conversationOrder"] })}>
          <Radio value="NEWEST_FIRST">{t("settings.newestFirst")}</Radio>
          <Radio value="OLDEST_FIRST">{t("settings.oldestFirst")}</Radio>
        </Radio.Group>
        <Checkbox checked={s.previewText} onChange={(e) => save({ previewText: e.target.checked })}>{t("settings.previewText")}</Checkbox>
        <Checkbox checked={s.showSenderImages} onChange={(e) => save({ showSenderImages: e.target.checked })}>{t("settings.senderImages")}</Checkbox>
        <Checkbox checked={s.previewAttachments} onChange={(e) => save({ previewAttachments: e.target.checked })}>{t("settings.previewAttachments")}</Checkbox>
        <Checkbox checked={s.keyboardShortcuts} onChange={(e) => save({ keyboardShortcuts: e.target.checked })}>{t("settings.shortcuts")}</Checkbox>
        <Checkbox checked={s.sendAndArchive} onChange={(e) => save({ sendAndArchive: e.target.checked })}>{t("settings.sendAndArchive")}</Checkbox>
        <Checkbox checked={s.newMailSound} onChange={(e) => save({ newMailSound: e.target.checked })}>{t("settings.newMailSound")}</Checkbox>
        <Checkbox checked={s.emptyTrashOnSignOut} onChange={(e) => save({ emptyTrashOnSignOut: e.target.checked })}>{t("settings.emptyTrashOnSignOut")}</Checkbox>
        <Checkbox checked={s.desktopNotifications} onChange={(e) => {
          const on = e.target.checked;
          if (on && "Notification" in window && Notification.permission === "default") void Notification.requestPermission();
          save({ desktopNotifications: on });
        }}>{t("settings.notifications")}</Checkbox>
      </Space>
      <Form.Item label={t("settings.autoAdvance")} className="bm-settings-gap">
        <Select aria-label={t("settings.autoAdvance")} value={s.autoAdvance} onChange={(autoAdvance: MailSettings["autoAdvance"]) => save({ autoAdvance })}
          options={["LIST", "NEWER", "OLDER"].map((v) => ({ value: v, label: t(`settings.advance.${v}`) }))} />
      </Form.Item>
      <CalendarOptions s={s} save={save} />
      <Space wrap>
        <Link to="/settings?tab=templates">{t("nav.signatures")}</Link>
        <Link to="/settings/vacation">{t("nav.vacation")}</Link>
      </Space>
    </Form>
  );
}

function LabelSettings() {
  const { t } = useTranslation();
  const qc = useQueryClient();
  const labels = useQuery({ queryKey: mailKeys.labels, queryFn: () => api.get<Labels>("/api/v1/mail/labels") });
  const update = async (l: LabelSummary, patch: { showInList?: string; showInMessageList?: boolean }) => {
    // Name and colour go along: as they are now. Those of this page took back a new name given on another device.
    const { name, colorBg, colorText } = (await api.get<Labels>("/api/v1/mail/labels")).labels.find((x) => x.id === l.id) ?? l;
    await api.put(`/api/v1/mail/labels/${l.id}`, { name, colorBg, colorText, ...patch });
    await qc.invalidateQueries({ queryKey: mailKeys.labels });
  };
  return (
    <List className="bm-settings-list" dataSource={labels.data ? userLabels(labels.data.labels).concat(labels.data.labels.filter((l) => l.systemKey === null && l.showInList === "HIDE")) : []}
      renderItem={(l) => (
        <List.Item>
          <span className="bm-label-name">{l.name}</span>
          <Space wrap>
            <Select value={l.showInList} popupMatchSelectWidth={false} onChange={(v: string) => void update(l, { showInList: v })} aria-label={t("settings.showInList", { name: l.name })}
              options={["SHOW", "IF_UNREAD", "HIDE"].map((v) => ({ value: v, label: t(`settings.visibility.${v}`) }))} />
            <Checkbox checked={l.showInMessageList} onChange={(e) => void update(l, { showInMessageList: e.target.checked })}>{t("settings.showInMessages")}</Checkbox>
          </Space>
        </List.Item>
      )} />
  );
}

function InboxSettings() {
  const { t } = useTranslation();
  const s = useSettings();
  const save = useSaver();
  if (!s) return null;
  const all: Category[] = ["PRIMARY", "PROMOTIONS", "SOCIAL", "UPDATES", "FORUMS"];
  return (
    <Space direction="vertical" className="bm-settings-form">
      <Typography.Text>{t("settings.categoriesHint")}</Typography.Text>
      {all.map((c) => (
        <Checkbox key={c} checked={s.inboxCategories.includes(c)} disabled={c === "PRIMARY"}
          onChange={(e) => { const on = e.target.checked; save((now) => ({ inboxCategories: withChange(now.inboxCategories, on ? [] : [c], on ? [c] : []) })); }}>
          {t(`filters.cat.${c}`)}
        </Checkbox>
      ))}
      <Typography.Text type="secondary">{t("settings.categoriesRules")}</Typography.Text>
    </Space>
  );
}

function Accounts() {
  const { t } = useTranslation();
  const me = useMe();
  const from = useQuery({ queryKey: ["from-options"], queryFn: composeApi.fromOptions });
  const labels = useQuery({ queryKey: mailKeys.labels, queryFn: () => api.get<Labels>("/api/v1/mail/labels") });
  const quota = labels.data?.quotaBytes ?? 0;
  const used = labels.data?.usedBytes ?? 0;
  const changePassword = `${config().blueIdPortal.replace(/\/$/, "")}/portal/security`; // BlueID (docs/13)
  return (
    <Space direction="vertical" className="bm-settings-form">
      <Descriptions column={1} size="small" items={[{ key: "e", label: t("settings.address"), children: me.email }]} />
      <Typography.Title level={5}>{t("settings.sendAs")}</Typography.Title>
      <List size="small" dataSource={from.data ?? []} renderItem={(f) => <List.Item>{f.name ? `${f.name} <${f.address}>` : f.address}</List.Item>} />
      <Typography.Title level={5}>{t("settings.password")}</Typography.Title>
      <a href={changePassword}>{t("settings.changePassword")}</a>
      <Typography.Title level={5}>{t("settings.storage")}</Typography.Title>
      {quota > 0 && <Progress percent={Math.min(100, Math.round((used / quota) * 100))} aria-label={t("storage.tooltip")} />}
      <Typography.Text>{t("storage.used", { used: bytes(used, me.locale), quota: bytes(quota, me.locale) })}</Typography.Text>
      <MailAppsSettings />
    </Space>
  );
}

function Appearance() {
  const { t } = useTranslation();
  const s = useSettings();
  const save = useSaver();
  if (!s) return null;
  return (
    <Form layout="vertical" className="bm-settings-form">
      <Form.Item label={t("theme.title")}>
        <Radio.Group aria-label={t("theme.title")} value={s.theme} onChange={(e) => save({ theme: e.target.value as MailSettings["theme"] })}>
          {(["SYSTEM", "LIGHT", "DARK"] as const).map((v) => <Radio key={v} value={v}>{t(`theme.${v.toLowerCase()}`)}</Radio>)}
        </Radio.Group>
      </Form.Item>
      <Form.Item label={t("density.title")}>
        <Radio.Group aria-label={t("density.title")} value={s.density} onChange={(e) => save({ density: e.target.value as MailSettings["density"] })}>
          {(["DEFAULT", "COMFORTABLE", "COMPACT"] as const).map((v) => <Radio key={v} value={v}>{t(`density.${v.toLowerCase()}`)}</Radio>)}
        </Radio.Group>
      </Form.Item>
      <Form.Item label={t("textSize.title")}>
        <Radio.Group aria-label={t("textSize.title")} value={s.textSize} onChange={(e) => save({ textSize: e.target.value as TextSize })}>
          {textSizes.map((v) => <Radio key={v} value={v}>{t(`textSize.${v.toLowerCase()}`)}</Radio>)}
        </Radio.Group>
      </Form.Item>
      <Form.Item label={t("pane.title")}>
        <Radio.Group aria-label={t("pane.title")} value={s.readingPane} onChange={(e) => save({ readingPane: e.target.value as MailSettings["readingPane"] })}>
          {(["NONE", "RIGHT", "BELOW"] as const).map((v) => <Radio key={v} value={v}>{t(`pane.${v.toLowerCase()}`)}</Radio>)}
        </Radio.Group>
      </Form.Item>
      <Form.Item label={t("markRead.title")}>
        <Radio.Group aria-label={t("markRead.title")} value={s.markAsRead} onChange={(e) => save({ markAsRead: e.target.value as MailSettings["markAsRead"] })}>
          <Space direction="vertical">
            <Radio value="IMMEDIATE">{t("markRead.immediate")}</Radio>
            <Radio value="DELAY">
              <Space>
                {t("markRead.delay")}
                <InputNumber size="small" min={1} max={60} value={s.markAsReadSeconds} disabled={s.markAsRead !== "DELAY"} aria-label={t("markRead.seconds")}
                  onChange={(v) => v && save({ markAsReadSeconds: v })} addonAfter={t("markRead.secondsUnit")} />
              </Space>
            </Radio>
            <Radio value="ON_LEAVE">{t("markRead.onLeave")}</Radio>
            <Radio value="NEVER">{t("markRead.never")}</Radio>
          </Space>
        </Radio.Group>
      </Form.Item>
      <Alert type="info" showIcon message={t("settings.appearanceHint")} />
    </Form>
  );
}

/** Outlook calendar options: work days, work hours and a second time zone. */
function CalendarOptions({ s, save }: { s: MailSettings; save: (p: SettingsPatch) => void }) {
  const { t, i18n } = useTranslation();
  const dayName = (d: number) => new Intl.DateTimeFormat(i18n.language, { weekday: "short", timeZone: "UTC" }).format(new Date(Date.UTC(2026, 0, 4 + d)));
  const { locale, hourCycle } = useUserFormat();
  const clock = new Intl.DateTimeFormat(locale, { timeStyle: "short", timeZone: "UTC", hourCycle: hourCycle ?? undefined });
  const hours = Array.from({ length: 25 }, (_, h) => ({ value: h, label: clock.format(new Date(Date.UTC(2026, 0, 4, h))) }));
  if (!clock.resolvedOptions().hour12) hours[24]!.label = "24:00"; // the end of the day, not its beginning
  return (
    <section className="bm-cal-options" aria-label={t("settings.calendar.title")}>
      <Typography.Text strong>{t("settings.calendar.title")}</Typography.Text>
      <div>
        <Typography.Text>{t("settings.calendar.workDays")}</Typography.Text>{" "}
        <Checkbox.Group value={s.workDays} onChange={(v) => (v as number[]).length > 0 && save((now) => {
            const days = withChange(now.workDays, s.workDays, v as number[]).sort();
            return { workDays: days.length > 0 ? days : now.workDays };
          })}
          options={[1, 2, 3, 4, 5, 6, 0].map((d) => ({ value: d, label: dayName(d) }))} aria-label={t("settings.calendar.workDays")} />
      </div>
      <Space wrap>
        <Typography.Text>{t("settings.calendar.workHours")}</Typography.Text>
        <Select size="small" value={s.workStartHour} aria-label={t("settings.calendar.start")} options={hours.slice(0, 24).filter((h) => h.value < s.workEndHour)}
          onChange={(v: number) => save({ workStartHour: v })} />
        –
        <Select size="small" value={s.workEndHour} aria-label={t("settings.calendar.end")} options={hours.slice(1).filter((h) => h.value > s.workStartHour)}
          onChange={(v: number) => save({ workEndHour: v })} />
      </Space>
      <Space wrap>
        <Typography.Text>{t("settings.calendar.secondZone")}</Typography.Text>
        <Select size="small" showSearch allowClear style={{ minInlineSize: 220 }} value={s.secondTimeZone ?? undefined} placeholder={t("settings.calendar.noSecondZone")}
          aria-label={t("settings.calendar.secondZone")} filterOption={matchesTimeZone} options={timeZoneOptions()}
          onChange={(v: string | undefined) => save({ secondTimeZone: v ?? null })} />
      </Space>
      <Space align="start">
        <Switch size="small" checked={s.showWeekNumbers} onChange={(showWeekNumbers) => save({ showWeekNumbers })} aria-label={t("settings.calendar.weekNumbers")} />
        <Typography.Text>{t("settings.calendar.weekNumbers")}</Typography.Text>
      </Space>
      <Space wrap>
        {/* Outlook "Time scale". */}
        <Typography.Text>{t("settings.calendar.timeScale")}</Typography.Text>
        <Select size="small" style={{ minInlineSize: 120 }} value={s.calendarTimeScale} aria-label={t("settings.calendar.timeScale")}
          options={([5, 6, 10, 15, 30, 60] as const).map((m) => ({ value: m, label: t("settings.calendar.minutes", { count: m }) }))}
          onChange={(calendarTimeScale: MailSettings["calendarTimeScale"]) => save({ calendarTimeScale })} />
      </Space>
      <Space align="start">
        <Switch size="small" checked={s.eventsFromEmail} onChange={(eventsFromEmail) => save({ eventsFromEmail })} aria-label={t("settings.calendar.eventsFromEmail")} />
        <Typography.Text>{t("settings.calendar.eventsFromEmail")}</Typography.Text>
      </Space>
      <Space align="start">
        <Switch size="small" checked={s.deleteUpdatedInvitations} onChange={(deleteUpdatedInvitations) => save({ deleteUpdatedInvitations })}
          aria-label={t("settings.calendar.deleteUpdated")} />
        <Typography.Text>{t("settings.calendar.deleteUpdated")}</Typography.Text>
      </Space>
      <Space align="start">
        <Switch size="small" checked={s.showDeclinedEvents} onChange={(showDeclinedEvents) => save({ showDeclinedEvents })} aria-label={t("settings.calendar.declined")} />
        <Typography.Text>{t("settings.calendar.declined")}</Typography.Text>
      </Space>
      <Space align="start">
        <Switch size="small" checked={s.showLunarDates} onChange={(showLunarDates) => save({ showLunarDates })} aria-label={t("settings.calendar.lunarDates")} />
        <Typography.Text>{t("settings.calendar.lunarDates")}</Typography.Text>
      </Space>
      <Space wrap>
        <Typography.Text>{t("settings.calendar.defaultReminder")}</Typography.Text>
        <Select size="small" style={{ minInlineSize: 160 }} value={s.defaultReminderMinutes ?? -1} aria-label={t("settings.calendar.defaultReminder")}
          options={[-1, 0, 5, 10, 15, 30, 60, 120, 1440].map((m) => ({ value: m, label: m < 0 ? t("calendar.reminder.none") : t("calendar.reminder.before", { count: m }) }))}
          onChange={(m: number) => save({ defaultReminderMinutes: m < 0 ? null : m })} />
      </Space>
      <Space wrap>
        {/* Outlook "Add Holidays". */}
        <Typography.Text>{t("settings.calendar.holidays")}</Typography.Text>
        <Select size="small" style={{ minInlineSize: 160 }} value={s.holidayCountry ?? "NONE"} aria-label={t("settings.calendar.holidays")}
          options={[{ value: "NONE", label: t("settings.calendar.holidaysNone") }, { value: "VN", label: t("settings.calendar.holidaysVN") }, { value: "US", label: t("settings.calendar.holidaysUS") }]}
          onChange={(v: string) => save({ holidayCountry: v === "NONE" ? null : (v as "VN" | "US") })} />
      </Space>
      <CalendarFormatting s={s} save={save} />
    </section>
  );
}

