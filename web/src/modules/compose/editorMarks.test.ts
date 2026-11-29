import { describe, expect, it } from "vitest";
import { Editor } from "@tiptap/react";
import StarterKit from "@tiptap/starter-kit";
import { applyFormat, copyFormat, Subscript, Superscript } from "./editorMarks";

describe("superscript and subscript", () => {
  const make = (content: string) => new Editor({ extensions: [StarterKit, Superscript, Subscript], content });

  it("keep <sup> and <sub> from pasted or quoted mail", () => {
    const e = make("<p>H<sub>2</sub>O và x<sup>2</sup></p>");
    expect(e.getHTML()).toBe("<p>H<sub>2</sub>O và x<sup>2</sup></p>");
    e.destroy();
  });

  it("toggle on a selection, one excluding the other", () => {
    const e = make("<p>m2</p>");
    e.commands.setTextSelection({ from: 2, to: 3 });
    e.commands.toggleSuperscript();
    expect(e.getHTML()).toBe("<p>m<sup>2</sup></p>");
    e.commands.toggleSubscript();
    expect(e.getHTML()).toBe("<p>m<sub>2</sub></p>");
    e.commands.toggleSubscript();
    expect(e.getHTML()).toBe("<p>m2</p>");
    e.destroy();
  });
});

describe("format painter", () => {
  it("puts the copied character formatting on the selection, replacing its own and keeping links", () => {
    const e = new Editor({ extensions: [StarterKit, Superscript, Subscript], content: '<p><strong><em>ab</em></strong> <s>cd</s> <a href="https://x.vn">ef</a></p>' });
    e.commands.setTextSelection(2);
    const format = copyFormat(e);
    expect(format.map((m) => m.type).sort()).toEqual(["bold", "italic"]);
    e.commands.setTextSelection({ from: 4, to: 6 });
    expect(applyFormat(e, format)).toBe(true);
    e.commands.setTextSelection({ from: 7, to: 9 });
    applyFormat(e, format);
    expect(e.getHTML()).toBe('<p><strong><em>ab</em></strong> <strong><em>cd</em></strong> <a target="_blank" rel="noopener noreferrer nofollow" href="https://x.vn"><strong><em>ef</em></strong></a></p>');
    e.commands.setTextSelection(3);
    expect(applyFormat(e, format)).toBe(false);
    e.destroy();
  });
});

describe("horizontal line", () => {
  it("is kept as <hr> in the message", () => {
    const e = new Editor({ extensions: [StarterKit], content: "<p>a</p>" });
    e.commands.setTextSelection(2);
    e.commands.setHorizontalRule();
    expect(e.getHTML()).toContain("<hr>");
    e.destroy();
  });
});

