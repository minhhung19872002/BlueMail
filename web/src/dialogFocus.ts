/**
 * For a dialog that begins with typing: afterOpenChange={focusField}. antd draws a dialog hidden first, so autoFocus of a field in it does
 * nothing and what is typed goes nowhere. It comes after the opening animation: a person who is in another field of the dialog by then
 * stays there (BUG-1044: the menu they had opened closed, and what they typed went on in the first field).
 */
export function focusField(open: boolean, field = "input:not([type=checkbox], [type=radio]), textarea"): void {
  if (!open) return;
  const body = [...document.querySelectorAll(".ant-modal-body")].pop();
  if (body && !body.contains(document.activeElement)) body.querySelector<HTMLElement>(field)?.focus();
}
