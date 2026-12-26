import { create } from "zustand";

const Key = "bm-folded-headings";

/** The headings of the folder pane that can be folded, as in Outlook. */
export const headings = ["fav-head", "labels-head", "folders-head"] as const;
export type Heading = typeof headings[number];

export const isHeading = (key: string): key is Heading => (headings as readonly string[]).includes(key);

function read(): Heading[] {
  try {
    const v: unknown = JSON.parse(localStorage.getItem(Key) ?? "[]");
    return Array.isArray(v) ? v.filter((k): k is Heading => typeof k === "string" && isHeading(k)) : [];
  } catch {
    return [];
  }
}

/** Which headings are folded on this device; kept for the next visit. */
export const useFolded = create<{ folded: Heading[]; toggle: (h: Heading) => void }>()((set, get) => ({
  folded: read(),
  toggle: (h) => {
    const folded = get().folded.includes(h) ? get().folded.filter((x) => x !== h) : [...get().folded, h];
    set({ folded });
    try { localStorage.setItem(Key, JSON.stringify(folded)); } catch { /* no storage: until the page closes */ }
  },
}));
