import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import "../../i18n";
import "../../testCleanup";
import { composeApi, type Signature, type Template } from "../compose/composeApi";
import { SignaturesPage } from "./SignaturesPage";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;
vi.mock("../compose/LazyMailEditor", () => ({ MailEditor: ({ initialHtml }: { initialHtml: string }) => <p>{initialHtml}</p> }));

afterEach(() => vi.restoreAllMocks());

const wait = (ms: number) => new Promise((r) => setTimeout(r, ms));
const nameBox = () => document.querySelector<HTMLInputElement>(".ant-modal input[maxlength='200']");

/** Renames the one in the list, waits for the dialog to close and opens it again. */
async function renameAndReopen() {
  fireEvent.click(await screen.findByLabelText(/edit.*old name/i));
  fireEvent.change(nameBox()!, { target: { value: "New name" } });
  fireEvent.click(document.querySelector(".ant-modal-footer .ant-btn-primary")!);
  await waitFor(() => expect(nameBox()).toBeNull(), { timeout: 5000 });
  fireEvent.click(document.querySelector(".ant-tabs-tabpane-active .anticon-edit")!.closest("button")!);
}

describe("SignaturesPage", () => {
  it("opens a signature again as it was just saved", async () => {
    let stored: Signature = { id: "s", name: "Old name", html: "<p>x</p>", isDefaultNew: true, isDefaultReply: true, fromAddress: null };
    let reads = 0;
    vi.spyOn(composeApi, "signatures").mockImplementation(async () => { if (reads++ > 0) await wait(300); return [stored]; });
    vi.spyOn(composeApi, "saveSignature").mockImplementation(async (s) => { stored = { ...s, id: "s" }; return "s"; });
    render(<QueryClientProvider client={new QueryClient()}><App><SignaturesPage /></App></QueryClientProvider>);
    await renameAndReopen();
    expect(nameBox()!.value).toBe("New name");
  }, 30_000);

  it("opens a template again as it was just saved", async () => {
    let stored: Template = { id: "t", name: "Old name", subject: "s", html: "<p>x</p>" };
    let reads = 0;
    vi.spyOn(composeApi, "signatures").mockResolvedValue([]);
    vi.spyOn(composeApi, "templates").mockImplementation(async () => { if (reads++ > 0) await wait(300); return [stored]; });
    vi.spyOn(composeApi, "saveTemplate").mockImplementation(async (s) => { stored = { ...s, id: "t" }; return "t"; });
    render(<QueryClientProvider client={new QueryClient()}><App><SignaturesPage /></App></QueryClientProvider>);
    fireEvent.click(await screen.findByRole("tab", { name: /templates/i }));
    await act(() => wait(50));
    await renameAndReopen();
    expect(nameBox()!.value).toBe("New name");
  }, 30_000);

  it("a new signature is the default only when it is known to be the first", async () => {
    let answer: (s: Signature[]) => void = () => undefined;
    vi.spyOn(composeApi, "signatures").mockReturnValue(new Promise((r) => { answer = r; }));
    render(<QueryClientProvider client={new QueryClient()}><App><SignaturesPage /></App></QueryClientProvider>);
    const add = () => document.querySelector(".ant-tabs-tabpane-active .anticon-plus")!.closest("button")!;
    fireEvent.click(add());
    await act(() => wait(50));
    const boxes = () => [...document.querySelectorAll<HTMLInputElement>(".ant-modal input[type=checkbox]")].map((x) => x.checked);
    expect(boxes(), "the list is not there yet").not.toEqual([true, true]);
    await act(async () => { answer([{ id: "s", name: "Old name", html: "", isDefaultNew: true, isDefaultReply: true, fromAddress: null }]); await wait(50); });
    fireEvent.click(add());
    await waitFor(() => expect(boxes()).toEqual([false, false]));
  }, 30_000);
});
