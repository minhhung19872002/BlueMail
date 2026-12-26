import { useEffect } from "react";

const windows = ".ant-modal-root, .ant-drawer, .bm-compose";
const typed = "input:not([type=checkbox], [type=radio]), textarea, [contenteditable=true]"; // on a phone the keyboard would come up again

/**
 * A dialog taken off the page when it is done (saved, sent) left the keyboard at the very beginning of the page. It goes back to what had
 * the focus before, as antd does for a dialog that closes and stays.
 */
export function FocusReturn() {
  useEffect(() => {
    let before: HTMLElement[] = [];
    const note = (e: FocusEvent) => {
      if (!(e.target instanceof HTMLElement)) return;
      const now = e.target;
      before = [...before.filter((x) => x !== now && x.isConnected), now]; // each once: no more than the page has
    };
    const back = () => {
      if (document.activeElement && document.activeElement !== document.body) return;
      const dialog = [...document.querySelectorAll<HTMLElement>(".ant-modal-wrap, .ant-drawer")].filter((x) => x.style.display !== "none").pop();
      const last = before.filter((x) => x.isConnected && (!dialog || dialog.contains(x))).pop();
      if (last && !last.matches(typed)) last.focus({ preventScroll: true });
    };
    const seen = new MutationObserver((changes) => {
      const gone = changes.some((c) => [...c.removedNodes].some((n) => n instanceof Element && (n.matches(windows) || n.querySelector(windows))));
      if (gone) window.setTimeout(back, 0); // what the page focuses itself comes first
    });
    document.addEventListener("focusin", note);
    seen.observe(document.body, { childList: true, subtree: true });
    return () => {
      document.removeEventListener("focusin", note);
      seen.disconnect();
    };
  }, []);
  return null;
}
