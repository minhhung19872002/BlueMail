import { useCallback, useRef, useState } from "react";

/** What `form.validateFields()` rejects with when something is missing or wrong: the fields say so themselves. */
export const formRefused = (e: unknown): boolean => typeof e === "object" && e !== null && "errorFields" in e;

/**
 * Runs one piece of work at a time: `[busy, once]`. A dialog passes `confirmLoading={busy}` and `onOk={() => void once(save)}`;
 * without it a double click on "Save" saved twice (BUG-638). A form that refuses its fields ends the work without an error.
 */
export function useOnce(): [boolean, (work: () => Promise<unknown>) => Promise<void>] {
  const running = useRef(false);
  const [busy, setBusy] = useState(false);
  const once = useCallback(async (work: () => Promise<unknown>) => {
    if (running.current) return;
    running.current = true;
    setBusy(true);
    try {
      await work();
    } catch (e) {
      if (!formRefused(e)) throw e;
    } finally {
      running.current = false;
      setBusy(false);
    }
  }, []);
  return [busy, once];
}
