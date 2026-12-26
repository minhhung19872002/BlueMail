import { describe, expect, it } from "vitest";
import { ShortcutReader, helpRows, inverse, isTyping } from "./shortcuts";

const none = { ctrl: false, alt: false, meta: false };

describe("keyboard shortcuts", () => {
  it("reads single keys and two-key sequences within 1.5 s", () => {
    let t = 0;
    const r = new ShortcutReader(() => t);
    expect(r.read("c", none)).toBe("compose");
    expect(r.read("g", none)).toBeNull();
    expect(r.read("i", none)).toBe("goInbox");
    expect(r.read("*", none)).toBeNull();
    expect(r.read("a", none)).toBe("selectAll");
    r.read("g", none);
    t = 2000;
    expect(r.read("i", none)).toBeNull();
    expect(r.read("I", none)).toBe("markRead");
    expect(r.read("c", { ctrl: true, alt: false, meta: false })).toBeNull();
  });

  it("covers every key of PROMPT 6.12 and undo has an inverse for list actions", () => {
    const keys = helpRows.map((h) => h.keys);
    for (const k of ["c", "/", "j", "k", "n", "p", "o", "Enter", "u", "e", "#", "!", "s", "+", "-", "x", "r", "a", "f", "Shift+i", "Shift+u", "l", "v", "b", "m", "z",
      "g i", "g s", "g t", "g d", "g a", "* a", "* n", "Esc", "?"]) {
      expect(keys).toContain(k);
    }
    expect(inverse.archive).toBe("moveToInbox");
    expect(inverse.snooze).toBe("unsnooze");
  });

  it("leaves the keys to a dialog or a message being written, and Enter to the button in focus", () => {
    document.body.innerHTML = `
      <div role="dialog"><button id="ok">OK</button><span id="plain" tabindex="0"></span></div>
      <button id="archive"><span id="icon"></span></button><a id="link" href="/x">x</a><input type="checkbox" id="check">
      <button class="bm-conv-main" id="row">Subject</button>`;
    const at = (id: string) => document.getElementById(id);
    for (const id of ["ok", "plain"]) for (const key of ["#", "Enter", "Escape"]) expect(isTyping(at(id), key), id + key).toBe(true);
    for (const id of ["archive", "icon", "link"]) {
      expect(isTyping(at(id), "Enter"), id).toBe(true);
      expect(isTyping(at(id), "#"), id).toBe(false);
    }
    expect(isTyping(at("row"), "Enter")).toBe(false); // the row the keyboard is on, which j and k moved
    expect(isTyping(at("check"), "Enter")).toBe(false);
    expect(isTyping(document.body, "Enter")).toBe(false);
    document.body.innerHTML = "";
  });
});
