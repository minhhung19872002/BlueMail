/**
 * For a dialog that begins with typing: afterOpenChange={focusField}. antd draws a dialog hidden first, so autoFocus of a field in it does
 * nothing and what is typed goes nowhere.
 */
export function focusField(open: boolean, field = "input:not([type=checkbox], [type=radio]), textarea"): void {
  if (open) [...document.querySelectorAll(".ant-modal-body")].pop()?.querySelector<HTMLElement>(field)?.focus();
}
