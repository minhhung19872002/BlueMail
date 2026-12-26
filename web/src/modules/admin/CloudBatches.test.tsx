import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { AdminPermission } from "./adminApi";
import { CloudMigration } from "./CloudMigration";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;

describe("migration batches", () => {
  it("a batch started again is shown running, not with the end of the run before", async () => {
    let status = "DONE";
    const batch = () => ({ id: "b1", name: "Batch one", connectionId: "c1", kind: "M365", workloads: ["MAIL"], status, counts: { users: 1, queued: 0, running: 0, done: 1, failed: 0, cancelled: 0, notStarted: 0 },
      runs: 1, lastRunAt: null, createdAt: "2026-12-24T00:00:00Z", mailSince: null });
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/batches/b1") ? { batch: batch(), users: [] } : path.endsWith("/batches") ? [batch()] : [])) as typeof api.get);
    vi.spyOn(api, "post").mockImplementation((async () => { status = "RUNNING"; return { started: 1, busy: [] }; }) as never);
    const client = new QueryClient({ defaultOptions: { queries: { staleTime: 30_000 } } }); // as main.tsx
    render(<MemoryRouter><QueryClientProvider client={client}><App><MeContext.Provider value={me}><CloudMigration /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(await screen.findByText("Batch one"));
    await waitFor(() => expect(document.querySelector(".ant-drawer .ant-tag")?.textContent).toBe(en.cloudMigration.status.DONE));
    fireEvent.click(document.querySelector<HTMLElement>(".ant-drawer-close")!);
    await waitFor(() => expect(document.querySelector(".ant-drawer .ant-tag")).toBeNull());
    fireEvent.click(screen.getByText(en.cloudMigration.runAgain));
    await screen.findByText(en.cloudMigration.status.RUNNING);
    fireEvent.click(screen.getByText("Batch one"));
    await waitFor(() => expect(document.querySelector(".ant-drawer .ant-tag")?.textContent).toBe(en.cloudMigration.status.RUNNING));
  }, 30_000);
});

describe("days in cloud migration", () => {
  const away = { ...me, timeZone: "America/Los_Angeles" } as Me;
  const show = () => render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={away}><CloudMigration /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  const connection = { id: "c1", kind: "M365", name: "Contoso", directoryId: null, clientId: null, clientEmail: null, hasSecret: true, secretExpiresAt: "2027-01-15T00:00:00Z",
    createdAt: "2026-12-24T00:00:00Z", checkedAt: null, check: null };

  it("the day a secret expires is the day typed in, west of Greenwich too", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/connections") ? [connection] : [])) as typeof api.get);
    show();
    await screen.findByText(en.cloudMigration.expires.replace("{at}", "Jan 15, 2027"));
  }, 30_000);

  it("mail since a day starts at midnight in the zone the page shows", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/connections") ? [connection] : [])) as typeof api.get);
    const post = vi.spyOn(api, "post").mockImplementation((() => new Promise(() => undefined)) as never);
    show();
    fireEvent.click(await screen.findByText(en.cloudMigration.newBatch));
    fireEvent.mouseDown(await waitFor(() => { const e = document.querySelector<HTMLElement>(".ant-modal .ant-select-selector"); expect(e).toBeTruthy(); return e!; }));
    fireEvent.click(await screen.findByText(`Contoso (${en.cloudMigration.kind.M365})`));
    fireEvent.change(document.getElementById("cm-batch-name")!, { target: { value: "One" } });
    const since = document.getElementById("cm-mail-since")!;
    expect(since.getAttribute("type")).not.toBe("date"); // the browser's own field is in the browser's language: "mm/dd/yyyy" in Vietnamese
    fireEvent.mouseDown(since);
    fireEvent.change(since, { target: { value: "2026-11-05" } });
    fireEvent.keyDown(since, { key: "Enter", code: "Enter", keyCode: 13 });
    fireEvent.change(document.getElementById("cm-people")!, { target: { value: "a@contoso.test,a@x.test" } });
    fireEvent.click(screen.getByText(en.cloudMigration.start));
    await waitFor(() => expect(post).toHaveBeenCalledTimes(1));
    expect(post.mock.calls[0]![1]).toMatchObject({ mailSince: "2026-11-05T08:00:00.000Z" });
  }, 30_000);
});
