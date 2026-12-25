import { api } from "../../api/client";
import type { FreeBusy } from "./calendarView";

// The user's calendar (docs/05-api.md "Calendar").

export interface Attendee {
  name: string | null;
  address: string;
  response: string | null;
}

/** One occurrence of an event in the requested window. */
export interface CalendarEvent {
  id: string;
  uid: string;
  summary: string;
  location: string | null;
  description: string | null;
  start: string;
  end: string;
  allDay: boolean;
  timeZone: string;
  recurrenceRule: string | null;
  recurring: boolean;
  /** The start of the first time of a series: what "the whole series" is changed from. */
  seriesStart?: string | null;
  isOrganizer: boolean;
  organizerEmail: string | null;
  organizerName: string | null;
  attendees: Attendee[];
  myResponse: string | null;
  status: string;
  reminderMinutes: number | null;
  color: string | null;
  /** Outlook "Show as". */
  showAs: ShowAs;
  /** Outlook "Private": on someone else's calendar only the time is sent (summary empty). */
  private: boolean;
  /** "BIRTHDAY": a contact's birthday (read-only; the id is the contact's). "HOLIDAY": a public holiday (read-only). */
  kind?: "EVENT" | "BIRTHDAY" | "ANNIVERSARY" | "HOLIDAY";
  /** The colour of the first matching "Conditional formatting" rule (display only; set by the calendar page). */
  formatColor?: string;
  /** Set on events of a calendar shared with the user (whose it is and what they may do). */
  owner?: SharedCalendar;
}

export interface SharedCalendar {
  userId: string;
  email: string;
  name: string;
  permission: "VIEW" | "EDIT";
}

export interface CalendarShares {
  mine: SharedCalendar[];
  withMe: SharedCalendar[];
}

export interface CalendarFeed {
  active: boolean;
  detail: "BUSY" | "FULL" | null;
  createdAt: string | null;
  /** Only in the answer that made the link. */
  url: string | null;
  /** What the organisation lets this person publish (policies calendar_publishing and calendar_publishing_details). */
  allowed: ("BUSY" | "FULL")[];
}

export interface EventInput {
  /** Outlook "Send updates only to added or deleted attendees" (when only the guest list changed). */
  updateOnlyChanged?: boolean;
  summary: string;
  location: string | null;
  description: string | null;
  start: string;
  end: string;
  allDay: boolean;
  timeZone: string;
  recurrenceRule: string | null;
  attendees: { name: string | null; address: string }[];
  reminderMinutes: number | null;
  color: string | null;
  showAs: ShowAs;
  private: boolean;
}

export const showAsValues = ["FREE", "WORKINGELSEWHERE", "TENTATIVE", "BUSY", "OOF"] as const;
export type ShowAs = (typeof showAsValues)[number];

export const calendarKeys = { all: ["calendar"] as const, range: (from: string, to: string) => ["calendar", from, to] as const };

/** A meeting room of the organisation (Room Finder). */
export interface CalendarRoom {
  id: string;
  name: string;
  email: string;
  capacity: number | null;
  location: string | null;
}

/** A day of the Vietnamese lunar calendar (Outlook "Add a global calendar"). */
export interface LunarDate {
  date: string;
  day: number;
  month: number;
  leap: boolean;
}

export const calendarApi = {
  rooms: () => api.get<CalendarRoom[]>("/api/v1/calendar/rooms"),
  /** Lunar dates of the days from..to (yyyy-MM-dd, at most 62 days). */
  lunar: (from: string, to: string) => api.get<LunarDate[]>(`/api/v1/calendar/lunar?from=${from}&to=${to}`),
  list: (from: string, to: string, owner?: string) =>
    api.get<CalendarEvent[]>(`/api/v1/calendar/events?from=${encodeURIComponent(from)}&to=${encodeURIComponent(to)}${owner ? `&owner=${owner}` : ""}`),
  shares: () => api.get<CalendarShares>("/api/v1/calendar/shares"),
  feed: () => api.get<CalendarFeed>("/api/v1/calendar/feed"),
  publish: (detail: "BUSY" | "FULL" | null) => api.put<CalendarFeed>("/api/v1/calendar/feed", { detail }),
  setShare: (email: string, permission: "VIEW" | "EDIT" | "NONE") => api.put<CalendarShares>("/api/v1/calendar/shares", { email, permission }),
  create: (e: EventInput) => api.post<CalendarEvent>("/api/v1/calendar/events", e),
  /** With `occurrence` (its start): Outlook "Open this occurrence", only that time changes (it becomes an event of its own). */
  update: (id: string, e: EventInput, owner?: string, occurrence?: string) => {
    const q = new URLSearchParams();
    if (owner) q.set("owner", owner);
    if (occurrence) q.set("occurrence", occurrence);
    return api.put<CalendarEvent>(`/api/v1/calendar/events/${id}${q.size > 0 ? "?" + q.toString() : ""}`, e);
  },
  freeBusy: (addresses: string[], from: string, to: string) =>
    api.get<FreeBusy[]>(`/api/v1/calendar/freebusy?${addresses.map((a) => "address=" + encodeURIComponent(a)).join("&")}&from=${encodeURIComponent(from)}&to=${encodeURIComponent(to)}`),
  /** Outlook "Forward" on a meeting. */
  forward: (id: string, addresses: string[]) => api.post<CalendarEvent>(`/api/v1/calendar/events/${id}/forward`, { addresses }),
  remove: (id: string, occurrence?: string, owner?: string, decline = false) => {
    const q = new URLSearchParams();
    if (occurrence) q.set("occurrence", occurrence);
    if (owner) q.set("owner", owner);
    if (decline) q.set("decline", "true"); // a guest: the organizer is told
    return api.delete<boolean>(`/api/v1/calendar/events/${id}${q.size > 0 ? "?" + q.toString() : ""}`);
  },
};
