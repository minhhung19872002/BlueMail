import { App } from "antd";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render, screen, waitFor } from "@testing-library/react";
import { expect, it, vi } from "vitest";
import type { LabelSummary, Me } from "../../api/types";
import { api } from "../../api/client";
import { MeContext } from "../../session";
import { InboxTabs } from "./InboxTabs";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;
globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as unknown as typeof ResizeObserver;

it("says which tab the Inbox's unread mail is in, without archived mail (BUG-1017)", async () => {
  const asked: string[] = [];
  vi.spyOn(api, "get").mockImplementation((path: string) => {
    if (!path.includes("conversations")) return Promise.resolve([] as never);
    asked.push(decodeURIComponent(path.replace(/\+/g, " ")));
    return Promise.resolve({ items: [], nextCursor: null, total: path.includes("updates") ? 16 : 0, totalExact: true, sort: "date" } as never);
  });
  // The label counters have archived mail too: 20 here, of which 16 are in the Inbox.
  const label = (id: string, systemKey: string, unread: number) => ({ id, systemKey, unread, name: id }) as unknown as LabelSummary;
  const labels = [label("in", "INBOX", 16), label("p", "CATEGORY_PRIMARY", 3), label("u", "CATEGORY_UPDATES", 20), label("s", "CATEGORY_SOCIAL", 0)];
  render(
    <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <App>
        <MeContext.Provider value={{ locale: "en", timeZone: "UTC", hourCycle: null, email: "lan@bluemail.test", permissions: [] } as unknown as Me}>
          <InboxTabs categories={["PRIMARY", "UPDATES", "SOCIAL"]} active="PRIMARY" labels={labels} onChange={() => undefined} />
        </MeContext.Provider>
      </App>
    </QueryClientProvider>);
  await waitFor(() => expect(screen.getByRole("tab", { name: /Updates/ }).textContent).toContain("16"));
  expect(screen.getByRole("tab", { name: /Primary/ }).textContent).not.toMatch(/\d/);
  expect(screen.getByRole("tab", { name: /Social/ }).textContent).not.toMatch(/\d/);
  expect(asked.filter((p) => p.includes("is:unread"))).toHaveLength(1);
}, 30_000);
