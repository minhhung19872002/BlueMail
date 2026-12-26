import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { useLocation, useNavigationType } from "react-router-dom";
import { create } from "zustand";
import { useCompose, type ComposeWindowState } from "./composeStore";

/** The reading pane on the screen, if any: where Outlook opens a message being written. */
export const useReadingPane = create<{ element: HTMLElement | null }>()(() => ({ element: null }));
export const setReadingPane = (element: HTMLElement | null) => useReadingPane.setState({ element });

export interface PaneBox { top: number; left: number; width: number; height: number }

/** Narrower or lower than this a message is written in a window of its own, as before. */
const MinWidth = 440;
const MinHeight = 320;

/** Where the reading pane is, followed while the panes and the window change size; null without room for writing. */
function usePaneBox(watch: boolean): PaneBox | null {
  const element = useReadingPane((s) => s.element);
  const [box, setBox] = useState<PaneBox | null>(null);
  useLayoutEffect(() => {
    if (!element || !watch) { setBox(null); return; }
    const measure = () => {
      const r = element.getBoundingClientRect();
      const next = r.width >= MinWidth && r.height >= MinHeight ? { top: r.top, left: r.left, width: r.width, height: r.height } : null;
      setBox((b) => (b && next && b.top === next.top && b.left === next.left && b.width === next.width && b.height === next.height ? b : next));
    };
    measure();
    const sizes = new ResizeObserver(measure);
    sizes.observe(element);
    sizes.observe(document.body);
    window.addEventListener("resize", measure);
    window.addEventListener("scroll", measure, true);
    return () => {
      sizes.disconnect();
      window.removeEventListener("resize", measure);
      window.removeEventListener("scroll", measure, true);
    };
  }, [element, watch]);
  return box;
}

const wantsPane = (w: ComposeWindowState) => !w.minimized && !w.maximized && !w.floating;

/**
 * Outlook: a message is written in the reading pane. One at a time: opening another, or a message of the list, puts the one being
 * written down to the bottom of the screen, where a click brings it back.
 */
export function usePaneCompose(windows: ComposeWindowState[]): { key: string | null; box: PaneBox | null } {
  const update = useCompose((s) => s.update);
  const box = usePaneBox(windows.length > 0);
  const wanting = windows.filter(wantsPane).map((w) => w.key);
  const before = useRef<string[]>([]);
  const current = wanting.filter((k) => !before.current.includes(k)).at(-1) ?? wanting.at(-1) ?? null;
  const names = wanting.join();
  useLayoutEffect(() => {
    before.current = wanting;
    if (box) for (const k of wanting) if (k !== current) update(k, { minimized: true });
  }, [names, box !== null]); // eslint-disable-line react-hooks/exhaustive-deps

  const location = useLocation();
  const how = useNavigationType();
  const open = new URLSearchParams(location.search).get("t");
  const last = useRef({ key: location.key, open });
  useEffect(() => {
    const was = last.current;
    last.current = { key: location.key, open };
    if (was.key === location.key || !open || (was.open === open && how !== "PUSH")) return;
    if (box && current) update(current, { minimized: true });
  }, [location.key]); // eslint-disable-line react-hooks/exhaustive-deps
  return { key: box ? current : null, box };
}
