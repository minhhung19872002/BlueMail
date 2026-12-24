import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import en from "../../i18n/locales/en.json";
import { ImapImportForm } from "./importExport";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

describe("ImapImportForm (BUG-674)", () => {
  it("wants a new test after another provider is chosen", async () => {
    vi.spyOn(api, "post").mockImplementation((async () => ({ ok: true, error: null, folders: 3, messages: 5, gmail: false })) as typeof api.post);
    render(<QueryClientProvider client={new QueryClient()}><App><ImapImportForm onStart={async () => undefined} /></App></QueryClientProvider>);
    fireEvent.change(screen.getByLabelText(en.import.host), { target: { value: "imap.old.test" } });
    fireEvent.change(screen.getByLabelText(en.import.username), { target: { value: "me@old.test" } });
    fireEvent.change(screen.getByLabelText(en.import.password), { target: { value: "x" } });
    fireEvent.click(screen.getByText(en.import.test));
    const start = screen.getByText(en.import.start).closest("button")!;
    await waitFor(() => expect(start.disabled).toBe(false), { timeout: 10_000 });
    fireEvent.mouseDown(screen.getByRole("combobox", { name: en.import.provider }));
    fireEvent.click(await screen.findByText("Yahoo"));
    expect((screen.getByLabelText(en.import.host) as HTMLInputElement).value).toBe("imap.mail.yahoo.com");
    await waitFor(() => expect(start.disabled).toBe(true));
  }, 30_000);
});
