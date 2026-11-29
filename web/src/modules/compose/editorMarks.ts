import { Mark } from "@tiptap/react";

declare module "@tiptap/react" {
  interface Commands<ReturnType> {
    superscript: { toggleSuperscript: () => ReturnType };
    subscript: { toggleSubscript: () => ReturnType };
  }
}

/** Outlook "Superscript" (Ctrl+Shift+=): <sup>, never together with subscript. */
export const Superscript = Mark.create({
  name: "superscript",
  excludes: "subscript",
  parseHTML: () => [{ tag: "sup" }],
  renderHTML: () => ["sup", 0],
  addCommands() {
    return { toggleSuperscript: () => ({ commands }) => commands.toggleMark(this.name) };
  },
  addKeyboardShortcuts() {
    return { "Mod-Shift-=": () => this.editor.commands.toggleSuperscript(), "Mod-.": () => this.editor.commands.toggleSuperscript() };
  },
});

/** Outlook "Subscript" (Ctrl+=): <sub>. */
export const Subscript = Mark.create({
  name: "subscript",
  excludes: "superscript",
  parseHTML: () => [{ tag: "sub" }],
  renderHTML: () => ["sub", 0],
  addCommands() {
    return { toggleSubscript: () => ({ commands }) => commands.toggleMark(this.name) };
  },
  addKeyboardShortcuts() {
    return { "Mod-=": () => this.editor.commands.toggleSubscript(), "Mod-,": () => this.editor.commands.toggleSubscript() };
  },
});
