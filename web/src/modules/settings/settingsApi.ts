import { useEffect } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api } from "../../api/client";
import { useUi, type Density, type ReadingPane, type ThemePreference } from "../../store/ui";

// Account settings stored on the server (mail.user_settings, PROMPT 6.11): they follow the user to every device.

export type HoverAction = "archive" | "trash" | "pin" | "read" | "flag" | "snooze" | "spam";
export const hoverActionNames: HoverAction[] = ["archive", "trash", "pin", "read", "flag", "snooze", "spam"];

export type MarkAsRead = "IMMEDIATE" | "DELAY" | "ON_LEAVE" | "NEVER";

export type Category = "PRIMARY" | "PROMOTIONS" | "SOCIAL" | "UPDATES" | "FORUMS";

export interface MailSettings {
  pageSize: 25 | 50 | 100;
  density: "DEFAULT" | "COMFORTABLE" | "COMPACT";
  /** Outlook "Text size" of the message list and reading pane. */
  textSize: TextSize;
  readingPane: "NONE" | "RIGHT" | "BELOW";
  conversationView: boolean;
  /** Outlook "Message preview": text under the subject, attachment names in the list. */
  /** Outlook default message font and size (new messages and replies). */
  composeFontFamily: "DEFAULT" | "SANS" | "SERIF" | "MONO";
  composeFontSize: "DEFAULT" | "SMALL" | "LARGE" | "HUGE";
  /** Outlook "Preview links in email": a pasted link gets a card with the page's title and description. */
  linkPreview: boolean;
  /** Outlook "Show sender images" in the message list. */
  showSenderImages: boolean;
  previewText: boolean;
  previewAttachments: boolean;
  /** Outlook "Customize actions": buttons shown when hovering a conversation (at most 4, in order). */
  hoverActions: HoverAction[];
  undoSendSeconds: 5 | 10 | 20 | 30;
  defaultReply: "REPLY" | "REPLY_ALL";
  externalImages: "ASK" | "ALWAYS";
  keyboardShortcuts: boolean;
  inboxCategories: Category[];
  theme: "SYSTEM" | "LIGHT" | "DARK";
  sendAndArchive: boolean;
  autoAdvance: "LIST" | "NEWER" | "OLDER";
  desktopNotifications: boolean;
  /** Outlook "Play a sound" on new mail. */
  newMailSound: boolean;
  /** Outlook "Empty my Deleted Items folder when signing out". */
  emptyTrashOnSignOut: boolean;
  /** Outlook "Read receipts" for mail that asks for one. */
  readReceipts: "ASK" | "ALWAYS" | "NEVER";
  /** Outlook Junk options: trust mail from my contacts / from people I email (when the sender is authenticated). */
  trustContacts: boolean;
  trustPeopleIEmail: boolean;
  /** Outlook Junk "International": top-level domains (without the dot) whose mail goes to Spam. */
  blockedTopLevelDomains: string[];
  /** Outlook "Safe Recipients": mail addressed to these (mailing lists) is not moved to Spam. */
  safeRecipients: string[];
  /** Outlook "Blocked Encodings List": language groups (CYRILLIC, CHINESE_SIMPLIFIED…). */
  blockedEncodings: string[];
  /** Outlook "Add Holidays": public holidays of this country on the calendar. */
  holidayCountry: "VN" | "US" | null;
  /** Outlook "Mark as read": when a conversation opened in the reading pane counts as read. */
  markAsRead: MarkAsRead;
  markAsReadSeconds: number;
  /** Outlook calendar options: work days (0 = Sunday) and hours, and a second time zone for the day/week views. */
  workDays: number[];
  workStartHour: number;
  workEndHour: number;
  secondTimeZone: string | null;
  /** Outlook calendar options: week numbers, and the reminder new events start with (minutes, null = none). */
  showWeekNumbers: boolean;
  /** Outlook calendar "Time scale": minutes per row of the day and week grid. */
  calendarTimeScale: 5 | 6 | 10 | 15 | 30 | 60;
  /** Outlook "Events from email": bookings in authenticated mail go on the calendar. */
  eventsFromEmail: boolean;
  /** Outlook "Delete invitations and responses that have been updated". */
  deleteUpdatedInvitations: boolean;
  /** Outlook "Show declined events" on my own calendar. */
  showDeclinedEvents: boolean;
  /** Outlook "Add a global calendar" (Vietnamese lunar): the lunar date under each day. */
  showLunarDates: boolean;
  /** Outlook Trust Center "Read all standard mail in plain text". */
  readAsPlainText: boolean;
  /** Outlook Trust Center "Add digital signature to outgoing messages" (S/MIME). */
  smimeSignAll: boolean;
  /** Outlook Trust Center "Encrypt contents and attachments for outgoing messages" (S/MIME). */
  smimeEncryptAll: boolean;
  /** Outlook "Compose messages in this format". */
  composeFormat: "HTML" | "PLAIN";
  /** Outlook "AutoArchive": days after which read Inbox mail is archived; null = off. */
  autoArchiveDays: number | null;
  defaultReminderMinutes: number | null;
  /** Outlook conversation settings: newest message on top, or oldest first. */
  conversationOrder: "NEWEST_FIRST" | "OLDEST_FIRST";
  /** Lists pinned at the top of the folder pane (paths such as /mail/inbox). */
  favorites: string[];
  /** Outlook "Quick Steps": named sequences of mail actions. */
  quickSteps: QuickStep[];
  /** Outlook "Calendar groups": named sets of shared calendars (user ids). */
  calendarGroups: CalendarGroup[];
  /** Outlook "Search Folders": saved searches in the folder pane. */
  searchFolders: SearchFolder[];
  /** Outlook calendar "Conditional formatting": the first enabled matching rule colours an event. */
  calendarFormatting: CalendarFormatRule[];
}

export type CalendarFormatField = "SUBJECT" | "ORGANIZER" | "LOCATION";

export interface CalendarFormatRule {
  id: string;
  name: string;
  field: CalendarFormatField;
  /** Text the field contains (case-insensitive). */
  contains: string;
  /** One of the event colours (calendarView `eventColors`). */
  color: string;
  enabled: boolean;
}

export interface SearchFolder {
  id: string;
  name: string;
  query: string;
}

export interface CalendarGroup {
  id: string;
  name: string;
  members: string[];
}

export interface QuickStepAction {
  action: string;
  labelId: string | null;
}

export interface QuickStep {
  id: string;
  name: string;
  actions: QuickStepAction[];
}

export interface Profile {
  locale: string | null;
  timeZone: string | null;
  hourCycle: "h12" | "h23" | null;
  weekStart: number | null;
}

export const settingsKey = ["settings"] as const;

export const settingsApi = {
  get: () => api.get<MailSettings>("/api/v1/me/settings"),
  change: (patch: Partial<MailSettings>) => api.patch<MailSettings>("/api/v1/me/settings", patch),
  saveProfile: (p: Profile) => api.put<boolean>("/api/v1/me/profile", p),
};

export type TextSize = "SMALL" | "MEDIUM" | "LARGE" | "XLARGE";
export const textSizes: TextSize[] = ["SMALL", "MEDIUM", "LARGE", "XLARGE"];

/** Server settings, mirrored into the device store the layout already reads (theme, density, pane, undo). */
export function useSettings(): MailSettings | undefined {
  const q = useQuery({ queryKey: settingsKey, queryFn: settingsApi.get, staleTime: 60_000 });
  const ui = useUi();
  useEffect(() => {
    const s = q.data;
    if (!s) return;
    const theme = s.theme.toLowerCase() as ThemePreference;
    const density = s.density.toLowerCase() as Density;
    const pane = s.readingPane.toLowerCase() as ReadingPane;
    if (ui.theme !== theme) ui.setTheme(theme);
    if (ui.density !== density) ui.setDensity(density);
    if (ui.readingPane !== pane) ui.setReadingPane(pane);
    if (ui.undoSeconds !== s.undoSendSeconds) ui.setUndoSeconds(s.undoSendSeconds);
    // Outlook "Text size": styles.css scales the message list and the reading pane by this attribute.
    document.documentElement.dataset.textSize = s.textSize.toLowerCase();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [q.data]);
  return q.data;
}

// One change after the other: the answer of an earlier one must not replace that of a later one.
let saving: Promise<unknown> = Promise.resolve();

/**
 * What to save. A list is given as a function of the settings as they are when its turn comes: made from the page's copy, two boxes
 * ticked quickly one after the other each sent the list without the other (BUG-764).
 */
export type SettingsPatch = Partial<MailSettings> | ((now: MailSettings) => Partial<MailSettings>);

/** What somebody added to a list or took out of it (`before` → `after`), done to the list as it is `now`. */
export const withChange = <T,>(now: readonly T[], before: readonly T[], after: readonly T[]): T[] => [
  ...now.filter((x) => after.includes(x) || !before.includes(x)),
  ...after.filter((x) => !before.includes(x) && !now.includes(x)),
];

/** Saves a change (only what changed: this page's copy of the others may be old, BUG-529) and refreshes everything that depends on it. */
export function useSaveSettings() {
  const qc = useQueryClient();
  return (patch: SettingsPatch): Promise<MailSettings> => {
    const done = saving.then(async () => {
      const saved = await settingsApi.change(
        typeof patch === "function" ? patch(qc.getQueryData<MailSettings>(settingsKey) ?? await settingsApi.get()) : patch);
      await qc.cancelQueries({ queryKey: settingsKey }); // a read begun before the change
      qc.setQueryData(settingsKey, saved);
      return saved;
    });
    saving = done.catch(() => undefined);
    return done;
  };
}
