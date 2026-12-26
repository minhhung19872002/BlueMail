import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import type { Editor } from "@tiptap/react";
import { describe, expect, it, vi } from "vitest";
import "../../i18n";
import en from "../../i18n/locales/en.json";
import "../../testCleanup";
import { composeApi, type Suggestion } from "./composeApi";
import { MailEditor } from "./MailEditor";

// jsdom does no layout; ProseMirror asks where the cursor is.
const box = { left: 0, top: 0, right: 0, bottom: 0, width: 0, height: 0, x: 0, y: 0, toJSON: () => ({}) } as DOMRect;
Range.prototype.getClientRects = () => [box] as unknown as DOMRectList;
Range.prototype.getBoundingClientRect = () => box;
document.elementFromPoint = () => null;

const png = (name: string) => new File([new Uint8Array([1])], name, { type: "image/png" });

async function open(props: Partial<Parameters<typeof MailEditor>[0]> = {}) {
  const at: { html: string; editor?: Editor } = { html: "" };
  render(<App><MailEditor initialHtml="<p></p>" ariaLabel="Body" onChange={(h) => { at.html = h; }} onReady={(e) => { at.editor = e; }} {...props} /></App>);
  await waitFor(() => expect(at.editor).toBeTruthy());
  return { at, body: screen.getByRole("textbox", { name: "Body" }) };
}

const paste = (body: HTMLElement, files: File[], html = "", text = "") => fireEvent.paste(body, {
  clipboardData: { files, types: [], getData: (type: string) => (type === "text/html" ? html : type.startsWith("text") || type === "Text" ? text : "") },
});

describe("MailEditor", () => {
  it("offers no pictures where they cannot be kept, and says so when one is pasted (BUG-662)", async () => {
    const { at, body } = await open();
    expect(screen.queryByLabelText(en.compose.image)).toBeNull();
    paste(body, [png("logo.png")]);
    expect(await screen.findByText(en.compose.noPictures)).toBeTruthy();
    expect(at.html).not.toContain("<img");
  }, 30_000);

  it("remembers which upload each pasted picture came from (BUG-661)", async () => {
    let n = 0;
    const { at, body } = await open({ onImage: () => { n++; return Promise.resolve({ id: `id${n}`, url: `blob:${n}` }); } });
    paste(body, [png("a.png"), png("b.png")]);
    await waitFor(() => expect(at.html).toContain("id2"));
    expect(at.html).toContain('data-upload="id1"');
    expect(at.html).toContain('src="blob:2"');
  }, 30_000);

  it("pastes cells copied in Excel as a table, not as their picture (BUG-662)", async () => {
    const onImage = vi.fn(() => Promise.resolve({ id: "id1", url: "blob:1" }));
    const { at, body } = await open({ onImage });
    paste(body, [png("image.png")], "<html><body><table><tr><td>Quy 1</td><td>120</td></tr></table></body></html>", "Quy 1\t120");
    await waitFor(() => expect(at.html).toContain("Quy 1"));
    expect(at.html).toContain("<table");
    expect(onImage).not.toHaveBeenCalled();
    // A picture copied in a browser also brings HTML, with nothing but the picture in it.
    paste(body, [png("image.png")], '<meta charset="utf-8"><img src="https://x.test/a.png">');
    await waitFor(() => expect(onImage).toHaveBeenCalledTimes(1));
  }, 30_000);

  it("never mentions somebody suggested for what was typed before (BUG-663)", async () => {
    const person = (name: string, address: string) => ({ kind: "user", name, address }) as Suggestion;
    const late: ((s: Suggestion[]) => void)[] = [];
    vi.spyOn(composeApi, "suggest").mockImplementation(() => new Promise((r) => { late.push(r); }));
    const onMention = vi.fn();
    const { at, body } = await open({ onImage: () => Promise.resolve(null), onMention });
    act(() => { at.editor!.commands.insertContent("@an"); });
    await waitFor(() => expect(late.length).toBe(1));
    act(() => { at.editor!.commands.insertContent("na"); });
    await waitFor(() => expect(late.length).toBe(2));
    await act(async () => { late[1]!([person("Anna", "anna@a.test")]); });
    await act(async () => { late[0]!([person("An", "an@a.test")]); }); // the earlier answer comes last
    act(() => { at.editor!.commands.insertContent("x"); }); // nobody is called that
    fireEvent.keyDown(body, { key: "Enter" });
    expect(onMention).not.toHaveBeenCalled();
  }, 30_000);

  it("adds no line break when Ctrl+Enter sends the message", async () => {
    const { at, body } = await open({ initialHtml: "<p>Best regards</p>" });
    act(() => { at.editor!.commands.focus("end"); });
    fireEvent.keyDown(body, { key: "Enter", ctrlKey: true });
    fireEvent.keyDown(body, { key: "Enter", metaKey: true });
    expect(at.editor!.getHTML()).toBe("<p>Best regards</p>");
    fireEvent.keyDown(body, { key: "Enter", shiftKey: true });
    expect(at.editor!.getHTML()).toContain("<br>");
  }, 30_000);
});
