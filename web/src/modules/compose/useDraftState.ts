import { useCallback, useRef, useState } from "react";
import type { DraftState } from "./composeApi";

type Change = Partial<DraftState> | ((s: DraftState) => Partial<DraftState>);

/**
 * The text and settings of a compose window. Changes build on the newest state, not on the one last drawn: two files whose upload
 * ended together were each added to the list without the other, and one was missing from the message (BUG-536).
 */
export function useDraftState() {
  const newest = useRef<DraftState | null>(null);
  const [state, setState] = useState<DraftState | null>(null);
  const load = useCallback((s: DraftState) => {
    newest.current = s;
    setState(s);
  }, []);
  const change = useCallback((c: Change) => {
    const s = newest.current;
    if (s) load({ ...s, ...(typeof c === "function" ? c(s) : c) });
  }, [load]);
  const latest = useCallback(() => newest.current, []);
  return { state, load, change, latest };
}
