import { describe, expect, it } from "vitest";
import { Editor } from "@tiptap/react";
import StarterKit from "@tiptap/starter-kit";
import { Subscript, Superscript } from "./editorMarks";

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
