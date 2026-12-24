import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render, screen } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import en from "../../i18n/locales/en.json";
import * as mailApi from "../mail/mailApi";
import { AttachItem } from "./AttachItem";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

describe("AttachItem", () => {
  it("says so when the messages could not be loaded (BUG-653)", async () => {
    vi.spyOn(mailApi, "listConversations").mockRejectedValue(new Error("no connection"));
    render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><App>
      <AttachItem mailboxId={null} open onClose={() => undefined} onPick={() => undefined} /></App></QueryClientProvider>);
    expect(await screen.findByText(en.errors.loadList)).toBeTruthy();
    expect(screen.getByText(en.common.retry)).toBeTruthy();
  }, 30_000);
});
