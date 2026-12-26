import { api } from "../../api/client";

// Contacts, groups and the organisation directory (PROMPT 6.10, docs/05-api.md).

export interface LabeledValue {
  value: string;
  label: string | null;
}

export interface Contact {
  id: string;
  displayName: string;
  emails: LabeledValue[];
  phones: LabeledValue[];
  org: string | null;
  title: string | null;
  notes: string | null;
  hasPhoto: boolean;
  isAutoSaved: boolean;
  lastContactedAt: string | null;
  groupIds: string[];
  /** Outlook contact details. */
  department: string | null;
  website: string | null;
  addresses: LabeledValue[];
  /** "YYYY-MM-DD", or "--MM-DD" when the year is not known. */
  birthday: string | null;
  /** Outlook details: nickname, manager's name, anniversary ("YYYY-MM-DD"). */
  nickname: string | null;
  manager: string | null;
  anniversary: string | null;
  /** Outlook People "Favorites". */
  isFavorite?: boolean;
}

export interface ContactPage {
  items: Contact[];
  total: number;
  page: number;
  pageSize: number;
}

export interface ContactShare {
  userId: string;
  email: string;
  name: string;
}

/** Outlook "Share Contacts": who may read mine, whose I may open. */
export interface ContactShares {
  mine: ContactShare[];
  withMe: ContactShare[];
}

export interface ContactGroup {
  id: string;
  name: string;
  members: number;
}

export interface DirectoryEntry {
  kind: "USER" | "GROUP" | "SHARED" | "CONTACT";
  id: string;
  name: string;
  email: string;
  orgUnit: string | null;
}

export interface ContactInput {
  displayName: string;
  emails: LabeledValue[];
  phones: LabeledValue[];
  org: string | null;
  title: string | null;
  notes: string | null;
  groupIds: string[];
  department: string | null;
  website: string | null;
  addresses: LabeledValue[];
  birthday: string | null;
  nickname: string | null;
  manager: string | null;
  anniversary: string | null;
}

/** A birthday for display: "12 Apr 1985", or "12 Apr" without a year. */
export function birthdayLabel(b: string | null, locale: string): string | null {
  if (!b) return null;
  const noYear = b.startsWith("--");
  const d = new Date(Date.UTC(noYear ? 2000 : Number(b.slice(0, 4)), Number(b.slice(-5, -3)) - 1, Number(b.slice(-2))));
  return new Intl.DateTimeFormat(locale, { timeZone: "UTC", day: "numeric", month: "short", ...(noYear ? {} : { year: "numeric" }) }).format(d);
}

export const contactKeys = {
  all: ["contacts"] as const,
  groups: ["contact-groups"] as const,
  shares: ["contact-shares"] as const,
};

/** Photos changed on this page: the browser keeps one for minutes, and showed the old photo after a new one was saved. */
const newPhotos = new Map<string, number>();
export const photoVersion = (id: string): number => newPhotos.get(id) ?? 0;

export const contactsApi = {
  setFavorite: (id: string, favorite: boolean) => api.put<boolean>(`/api/v1/contacts/${id}/favorite`, { favorite }),
  list: (q: string, groupId: string | null, other: boolean, page: number, owner: string | null = null, favorites = false) => {
    const p = new URLSearchParams({ page: String(page), pageSize: "50", other: String(other) });
    if (favorites) p.set("favorites", "true");
    if (q) p.set("q", q);
    if (groupId) p.set("groupId", groupId);
    if (owner) p.set("owner", owner);
    return api.get<ContactPage>(`/api/v1/contacts?${p.toString()}`);
  },
  save: (id: string | null, c: ContactInput) => (id ? api.put<string>(`/api/v1/contacts/${id}`, c) : api.post<string>("/api/v1/contacts", c)),
  remove: (ids: string[]) => api.post<number>("/api/v1/contacts/delete", { ids }),
  photo: (id: string) => api.blob(`/api/v1/contacts/${id}/photo${photoVersion(id) ? `?v=${photoVersion(id)}` : ""}`),
  setPhoto: async (id: string, file: File) => {
    const form = new FormData();
    form.append("file", file);
    await api.form<boolean>(`/api/v1/contacts/${id}/photo`, form, "PUT");
    newPhotos.set(id, Date.now());
  },
  groups: () => api.get<ContactGroup[]>("/api/v1/contacts/groups"),
  shares: () => api.get<ContactShares>("/api/v1/contacts/shares"),
  setShare: (email: string, shared: boolean) => api.put<ContactShares>("/api/v1/contacts/shares", { email, shared }),
  saveGroup: (id: string | null, name: string) => (id ? api.put<string>(`/api/v1/contacts/groups/${id}`, { name }) : api.post<string>("/api/v1/contacts/groups", { name })),
  deleteGroup: (id: string) => api.delete<boolean>(`/api/v1/contacts/groups/${id}`),
  importFile: (file: File, groupId: string | null) => {
    const form = new FormData();
    form.append("file", file);
    return api.form<{ created: number; merged: number; skipped: number }>(`/api/v1/contacts/import${groupId ? `?groupId=${groupId}` : ""}`, form);
  },
  exportFile: (format: "vcf" | "csv", groupId: string | null) => api.blob(`/api/v1/contacts/export?format=${format}${groupId ? `&groupId=${groupId}` : ""}`),
  mergeDuplicates: () => api.post<number>("/api/v1/contacts/merge-duplicates", {}),
  directory: (q: string) => api.get<DirectoryEntry[]>(`/api/v1/contacts/directory?q=${encodeURIComponent(q)}`),
};
