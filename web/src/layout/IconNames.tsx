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

/** English names antd writes itself, whatever the language of the page. */
const antdNames: Record<string, string> = { Close: "common.close", "Increase Value": "common.increase", "Decrease Value": "common.decrease", "segmented control": "common.choices", to: "common.until" };
const antdNamed = ".ant-modal-close[aria-label], .ant-input-number-handler[aria-label], .ant-segmented[aria-label], .ant-picker-range-separator [aria-label]";
const translate = (e: Element, t: (key: string) => string) => {
  const key = e.getAttribute("data-bm-name") ?? antdNames[e.getAttribute("aria-label")!];
  if (!key) return;
  e.setAttribute("data-bm-name", key); // to name it again when the language changes
  e.setAttribute("aria-label", t(key));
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
    const hide = (root: ParentNode) => {
      root.querySelectorAll(".anticon[aria-label]").forEach(quiet);
      root.querySelectorAll(antdNamed).forEach((e) => translate(e, t));
    };
    hide(document);
    const seen = new MutationObserver((changes) => {
      for (const c of changes) for (const n of c.addedNodes) if (n instanceof Element) {
        if (n.matches(".anticon[aria-label]")) quiet(n);
        if (n.matches(antdNamed)) translate(n, t);
        hide(n);
      }
    });
    seen.observe(document.body, { childList: true, subtree: true });
    return () => seen.disconnect();
  }, [t]);
  return null;
}
