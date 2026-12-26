import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App, ConfigProvider } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { api } from "../api/client";
import type { Me } from "../api/types";
import en from "../i18n/locales/en.json";
import { MeContext } from "../session";
import { useMailbox } from "../store/mailbox";
import { useMailTargets } from "../store/mailTarget";
import { Ribbon } from "./Ribbon";
import "../i18n";
import "../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => { vi.restoreAllMocks(); useMailbox.setState({ mailboxId: null }); useMailTargets.getState().setList(null); });

/** Follow up tomorrow on the checked conversation, with a server that stars it or not. */
async function followUp(stars: boolean, choice = en.mail.followUp.tomorrow) {
  vi.spyOn(api, "get").mockImplementation((async (path: string) => path.includes("/labels") ? { labels: [], counts: [] }
    : path.includes("/settings") ? { theme: "LIGHT", density: "COMFORTABLE", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 10 } : {}) as typeof api.get);
  const post = vi.spyOn(api, "post").mockImplementation((async (path: string) => {
    if (path.includes("/actions") && !stars) throw new Error("away");
    return {};
  }) as typeof api.post);
  useMailTargets.getState().setList({ rows: { threadIds: ["t1"] }, count: 1, messageIds: ["m1"], unread: false, starred: false, pinned: false, leave: () => undefined });
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
  render(<MemoryRouter initialEntries={["/mail/inbox"]}><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><App><MeContext.Provider value={me}>
    <Ribbon onToggleFolders={() => undefined} onToggleMyDay={() => undefined} myDay={false} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  fireEvent.click(screen.getByRole("button", { name: en.ribbon.flag }));
  fireEvent.click(await screen.findByText(choice, { selector: ".ant-dropdown-menu-title-content" }));
  return post;
}

it("does not say a follow-up is set when the message could not be flagged (BUG-674)", async () => {
  const post = await followUp(false);
  await screen.findByText(en.errors.actionFailed);
  await new Promise((r) => setTimeout(r, 50));
  expect(screen.queryByText(en.mail.followUp.done)).toBeNull();
  expect(post.mock.calls.filter(([p]) => p.includes("/tasks"))).toHaveLength(0);
}, 30_000);

it("shows About in the theme and language of the app", async () => {
  vi.spyOn(api, "get").mockImplementation((async () => ({ labels: [], theme: "LIGHT", density: "COMFORTABLE", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 10 })) as typeof api.get);
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
  render(<ConfigProvider prefixCls="own"><MemoryRouter initialEntries={["/mail/inbox"]}><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}>
    <Ribbon onToggleFolders={() => undefined} onToggleMyDay={() => undefined} myDay={false} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter></ConfigProvider>);
  fireEvent.click(screen.getByRole("tab", { name: en.ribbon.tab.file }));
  fireEvent.click(screen.getByRole("button", { name: en.ribbon.about }));
  // A dialog opened outside the app's providers knows nothing of their settings (it was white in dark mode).
  expect((await screen.findAllByText(en.ribbon.aboutTitle))[0]!.closest(".own-modal")).not.toBeNull();
}, 30_000);

it("flags the message and makes the task", async () => {
  const post = await followUp(true);
  await screen.findByText(en.mail.followUp.done);
  await waitFor(() => expect(post.mock.calls.filter(([p]) => p.includes("/tasks"))).toHaveLength(1));
}, 30_000);

it("only flags mail of a shared mailbox: a task would look for it in the own one (BUG-683)", async () => {
  useMailbox.setState({ mailboxId: "box" });
  const post = await followUp(true, en.ribbon.flag);
  expect(screen.queryByText(en.mail.followUp.tomorrow)).toBeNull();
  await waitFor(() => expect(post.mock.calls.filter(([p]) => p.includes("/actions"))).toHaveLength(1));
  expect(post.mock.calls.filter(([p]) => p.includes("/tasks"))).toHaveLength(0);
}, 30_000);
