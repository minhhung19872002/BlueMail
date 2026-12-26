import { useCallback, useRef } from "react";

/**
 * Sends changes one after the other; `settled` reads the server's state once the last one waiting is through. For a list or a choice
 * that the page changes on the screen at once: the answer to the first change must not undo the second.
 */
export function useTurns(settled: () => Promise<unknown>): <T>(work: () => Promise<T>) => Promise<T> {
  const last = useRef<Promise<unknown>>(Promise.resolve());
  const waiting = useRef(0);
  const after = useRef(settled);
  after.current = settled;
  return useCallback(<T>(work: () => Promise<T>) => {
    waiting.current++;
    const done = last.current.then(work);
    last.current = done.catch(() => undefined).then(() => { if (--waiting.current === 0) return after.current().catch(() => undefined); });
    return done;
  }, []);
}
