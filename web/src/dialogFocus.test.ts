import { afterEach, describe, expect, it } from "vitest";
import { focusField } from "./dialogFocus";

const dialog = () => {
  document.body.innerHTML = `<button id="behind"></button><div class="ant-modal-body"><input id="title"><input id="place"></div>`;
  return (id: string) => document.getElementById(id)!;
};

describe("focusField", () => {
  afterEach(() => { document.body.innerHTML = ""; });

  it("puts the cursor in the first field once the dialog is open", () => {
    const el = dialog();
    el("behind").focus();
    focusField(false);
    expect(document.activeElement).toBe(el("behind"));
    focusField(true);
    expect(document.activeElement).toBe(el("title"));
  });

  it("leaves a person who is in another field already (BUG-1044)", () => {
    const el = dialog();
    el("place").focus();
    focusField(true);
    expect(document.activeElement).toBe(el("place"));
  });
});
