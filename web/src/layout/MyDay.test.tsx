import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { api } from "../api/client";
import type { Me } from "../api/types";
import en from "../i18n/locales/en.json";
import { MeContext } from "../session";
import { MyDay } from "./MyDay";
import "../i18n";
import "../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

it("a task that could not be marked done is not left ticked", async () => {
  vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("tasks") ? [{ id: "t1", title: "Call An", important: false, completedAt: null }] : [])) as typeof api.get);
  vi.spyOn(api, "patch").mockRejectedValue(new Error("away"));
  vi.spyOn(api, "put").mockRejectedValue(new Error("away"));
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
  render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><MyDay open onClose={() => undefined} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  fireEvent.click(await screen.findByText(en.myDay.todo));
  const box = await screen.findByLabelText<HTMLInputElement>(en.tasks.markDone.replace("{title}", "Call An"));
  fireEvent.click(box);
  await screen.findByText(en.errors.actionFailed);
  await waitFor(() => expect(box.checked).toBe(false));
}, 30_000);
