import { useEffect } from "react";

/** An icon that carries only the English name of its picture ("plus", "info-circle"); one with a text of its own keeps it. */
const pictureName = (e: Element) => e.classList.contains(`anticon-${e.getAttribute("aria-label")}`);

/**
 * The icon library gives every icon its own English name, so "Tạo bộ lọc" was announced as "plus Tạo bộ lọc". What an icon means is said
 * by the text or the label of its button; the picture itself is decoration.
 */
export function IconNames() {
  useEffect(() => {
    const hide = (root: ParentNode) => {
      for (const e of root.querySelectorAll(".anticon[aria-label]")) if (pictureName(e)) e.setAttribute("aria-hidden", "true");
    };
    hide(document);
    const seen = new MutationObserver((changes) => {
      for (const c of changes) for (const n of c.addedNodes) if (n instanceof Element) {
        if (n.matches(".anticon[aria-label]") && pictureName(n)) n.setAttribute("aria-hidden", "true");
        hide(n);
      }
    });
    seen.observe(document.body, { childList: true, subtree: true });
    return () => seen.disconnect();
  }, []);
  return null;
}
