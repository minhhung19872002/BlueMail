import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { StoragePage } from "./StoragePage";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

it("shows the new sizes when \"delete older\" has finished", async () => {
  let job = "RUNNING";
  let asked = 0;
  vi.spyOn(api, "get").mockImplementation((async (path: string) => {
    if (path.startsWith("/api/v1/mail/bulk-jobs/")) {
      if (++asked === 2) job = "DONE";
      return { id: "j", status: job, total: 7, done: job === "DONE" ? 7 : 1, error: null };
    }
    return { usedBytes: 0, quotaBytes: 0, largest: [], folders: [{ labelId: "l", name: "Old", systemKey: null, bytes: 1, messages: job === "DONE" ? 3 : 10 }] };
  }) as typeof api.get);
  const post = vi.spyOn(api, "post").mockResolvedValue({ id: "j", status: "QUEUED", total: 0, done: 0, error: null });
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", permissions: [] } as unknown as Me;
  render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><StoragePage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  await screen.findByText("10");
  fireEvent.click(screen.getByText(en.storage.cleanShort));
  fireEvent.click(await screen.findByText(en.storage.period["1y"]));
  fireEvent.click(await screen.findByText(en.storage.cleanOk));
  await waitFor(() => expect(post).toHaveBeenCalled());
  expect(await screen.findByText("3", {}, { timeout: 8000 })).toBeTruthy();
}, 30_000);

it("writes how many messages a folder has as the person's language does", async () => {
  vi.spyOn(api, "get").mockResolvedValue({ usedBytes: 0, quotaBytes: 0, largest: [], folders: [{ labelId: "l", name: "Old", systemKey: null, bytes: 1, messages: 12345 }] });
  const me = { email: "me@x.test", locale: "vi", timeZone: "UTC", permissions: [] } as unknown as Me;
  render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><StoragePage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  expect(await screen.findByText("12.345")).toBeTruthy();
}, 30_000);
