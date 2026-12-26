import { useEffect } from "react";
import { useTranslation } from "react-i18next";

/** An icon that carries only the English name of its picture ("plus", "info-circle"); one with a text of its own keeps it. */
const pictureName = (e: Element) => e.classList.contains(`anticon-${e.getAttribute("aria-label")}`);

/** Named here: named again when the language changes. */
const named = new WeakSet<Element>();

/** Buttons antd draws with nothing but an icon: they get a real name instead. */
const nameButton = (button: Element | null, t: (key: string) => string) => {
  if (!button || (button.hasAttribute("aria-label") && !named.has(button))) return;
  const name = button.matches(".ant-pagination-item-link") ? button.parentElement?.getAttribute("title")
    : button.matches(".ant-tabs-nav-more") ? t("common.more") : button.matches(".ant-input-clear-icon, .ant-picker-clear") ? t("common.clear") : null;
  if (!name) return;
  button.setAttribute("aria-label", name);
  named.add(button);
};

/**
 * The icon library gives every icon its own English name, so "Tạo bộ lọc" was announced as "plus Tạo bộ lọc". What an icon means is said
 * by the text or the label of its button; the picture itself is decoration.
 */
export function IconNames() {
  const { t } = useTranslation();
  useEffect(() => {
    const quiet = (e: Element) => {
      if (!pictureName(e)) return;
      e.setAttribute("aria-hidden", "true");
      nameButton(e.closest("button, .ant-picker-clear"), t);
    };
    const hide = (root: ParentNode) => root.querySelectorAll(".anticon[aria-label]").forEach(quiet);
    hide(document);
    const seen = new MutationObserver((changes) => {
      for (const c of changes) for (const n of c.addedNodes) if (n instanceof Element) {
        if (n.matches(".anticon[aria-label]")) quiet(n);
        hide(n);
      }
    });
    seen.observe(document.body, { childList: true, subtree: true });
    return () => seen.disconnect();
  }, [t]);
  return null;
}
