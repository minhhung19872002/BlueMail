import { Mark, type Editor } from "@tiptap/react";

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

/** Character formatting copied by the Format Painter: mark names and attributes (links are not formatting). */
export type CopiedFormat = { type: string; attrs: Record<string, unknown> }[];

/** Outlook "Format Painter", step 1: the formatting where the selection starts (or the cursor is). */
export function copyFormat(editor: Editor): CopiedFormat {
  const { state } = editor;
  const marks = state.storedMarks ?? state.selection.$from.marks();
  return marks.filter((m) => m.type.name !== "link").map((m) => ({ type: m.type.name, attrs: { ...m.attrs } }));
}

/** Step 2: the selected text gets exactly that formatting (its own character formatting is replaced; links stay). */
export function applyFormat(editor: Editor, format: CopiedFormat): boolean {
  const { state } = editor;
  const { from, to, empty } = state.selection;
  if (empty) return false;
  let tr = state.tr;
  for (const type of Object.values(state.schema.marks)) {
    if (type.name !== "link") tr = tr.removeMark(from, to, type);
  }
  for (const m of format) {
    const type = state.schema.marks[m.type];
    if (type) tr = tr.addMark(from, to, type.create(m.attrs));
  }
  editor.view.dispatch(tr);
  return true;
}

