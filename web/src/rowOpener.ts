import type { KeyboardEvent } from "react";

/** For `onRow` of a table whose rows open something: with a click, and with Tab and Enter (by click only, the keyboard could not open anything). */
export const rowOpener = (open: () => void) => ({
  onClick: open,
  onKeyDown: (e: KeyboardEvent<HTMLElement>) => {
    if (e.key !== "Enter" || e.target !== e.currentTarget) return; // a button inside the row answers for itself
    e.preventDefault(); // the same key press would go on to what opens and takes the focus
    open();
  },
  tabIndex: 0,
  className: "bm-clickable",
});
