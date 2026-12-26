import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import en from "../../i18n/locales/en.json";
import { rememberSearch } from "./search";
import { SearchBox } from "./SearchBox";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

describe("SearchBox", () => {
  it("searches for what was typed, not for the first suggestion, when Enter is pressed", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("labels") ? { mailboxId: "box", labels: [] } : [])) as typeof api.get);
    rememberSearch("box", "invoice 2024");
    let at = "";
    const Where = () => { at = decodeURIComponent(useLocation().search); return null; };
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><SearchBox /><Where /></QueryClientProvider></MemoryRouter>);
    const input = screen.getByRole("combobox");
    fireEvent.mouseDown(input);
    fireEvent.change(input, { target: { value: "inv" } });
    await screen.findAllByText("invoice 2024");
    const press = (key: string, keyCode: number) => { if (fireEvent.keyDown(input, { key, keyCode, which: keyCode }) && key === "Enter") fireEvent.submit(input.closest("form")!); fireEvent.keyUp(input, { key, keyCode }); };
    press("Enter", 13);
    await waitFor(() => expect(at).toBe("?q=inv"));

    fireEvent.change(input, { target: { value: "invo" } });
    await screen.findAllByText("invoice 2024");
    press("ArrowDown", 40);
    press("Enter", 13);
    await waitFor(() => expect(at).toBe("?q=invoice 2024"));
  }, 30_000);

  it("searches for what was typed when Enter comes in the moment the suggestions appear (BUG-863)", async () => {
    let answer: () => void = () => undefined;
    const labels = new Promise((done) => { answer = () => done({ mailboxId: "box", labels: [] }); });
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("labels") ? labels : [])) as typeof api.get);
    rememberSearch("box", "invoice 2024");
    let at = "";
    const Where = () => { at = decodeURIComponent(useLocation().search); return null; };
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><SearchBox /><Where /></QueryClientProvider></MemoryRouter>);
    const input = screen.getByRole<HTMLInputElement>("combobox");
    fireEvent.mouseDown(input);
    fireEvent.change(input, { target: { value: "inv" } });
    // The observer runs right after the list is drawn, before it has taken back its choice of the first suggestion.
    const pressed = new Promise<void>((done) => {
      const seen = new MutationObserver(() => {
        if (!screen.queryAllByText("invoice 2024").length) return;
        seen.disconnect();
        input.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", keyCode: 13, which: 13, bubbles: true, cancelable: true } as KeyboardEventInit));
        done();
      });
      seen.observe(document.body, { childList: true, subtree: true });
    });
    answer();
    await pressed;
    await waitFor(() => expect(at).toBe("?q=inv"));
    expect(input.value).toBe("inv");
  }, 30_000);

  it("names every box of the advanced search", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("labels") ? { mailboxId: "box", labels: [] } : [])) as typeof api.get);
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><SearchBox /></QueryClientProvider></MemoryRouter>);
    fireEvent.click(screen.getByRole("button", { name: en.search.advanced }));
    for (const k of ["from", "to", "subject", "hasWords", "notWords"] as const) expect(await screen.findByRole("textbox", { name: en.search.f[k] })).toBeTruthy();
  }, 30_000);
});
