import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, render, screen } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import { MeContext } from "../../session";
import { MailboxPage } from "./MailboxPage";
import "../../i18n";
import "../../testCleanup";

vi.mock("./ConversationList", () => ({ ConversationList: () => null }));
window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

describe("MailboxPage", () => {
  it("keeps the order of its hooks when the labels arrive after the first render", async () => {
    let arrive: (v: unknown) => void = () => undefined;
    vi.spyOn(api, "get").mockImplementation((async (path: string) =>
      path === "/api/v1/mail/labels" ? new Promise((yes) => { arrive = yes as typeof arrive; }) : { inboxCategories: ["PRIMARY"], searchFolders: [], theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM" }) as typeof api.get);
    const errors: string[] = [];
    vi.spyOn(console, "error").mockImplementation((...a: unknown[]) => void errors.push(String(a[0])));
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
    render(
      <MemoryRouter initialEntries={["/mail/inbox"]}><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}>
        <Routes><Route path="/mail/:label" element={<MailboxPage />} /></Routes>
      </MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    await act(async () => arrive({ labels: [{ id: "l0", systemKey: "INBOX", name: "INBOX" }] }));
    await screen.findByRole("heading", { name: "Inbox" });
    expect(errors.filter((e) => /order of Hooks|more hooks/.test(e))).toEqual([]);
  }, 30_000);
});
