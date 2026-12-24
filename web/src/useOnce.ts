import { useCallback, useRef, useState } from "react";

/**
 * Runs one piece of work at a time: `[busy, once]`. A dialog passes `confirmLoading={busy}` and `onOk={() => void once(save)}`;
 * without it a double click on "Save" saved twice (BUG-638).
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
    } finally {
      running.current = false;
      setBusy(false);
    }
  }, []);
  return [busy, once];
}
