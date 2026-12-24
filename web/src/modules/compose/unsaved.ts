/** What an open compose window still holds that the server does not have. */
export interface Unsaved {
  /** Text not saved yet, or a file still on its way. */
  any: () => boolean;
  /** Saves it; false when something stays unsaved. */
  save: () => Promise<boolean>;
}

const windows = new Map<string, Unsaved>();

export function watchUnsaved(key: string, w: Unsaved): () => void {
  windows.set(key, w);
  return () => { windows.delete(key); };
}

/** Saves every open message; false when one could not be saved. */
export async function saveAllDrafts(): Promise<boolean> {
  return (await Promise.all([...windows.values()].map((w) => w.save()))).every(Boolean);
}

/** The person chose to leave without them: the browser does not ask again. */
export function forgetUnsaved(): void {
  windows.clear();
}

/** Closing or reloading the tab lost what the last save did not have, without a word (BUG-658): the browser asks, and it is saved meanwhile. */
export function askBeforeLeaving(e: BeforeUnloadEvent): void {
  if (![...windows.values()].some((w) => w.any())) return;
  e.preventDefault();
  void saveAllDrafts();
}
