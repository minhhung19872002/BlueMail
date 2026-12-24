import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import { MeContext } from "../../session";
import { ConversationList } from "./ConversationList";
import "../../i18n";
import "../../testCleanup";

afterEach(() => vi.restoreAllMocks());

const conversation = (n: number) => ({
  threadId: `t${n}`, latestMessageId: `m${n}`, lastMessageAt: "2026-12-24T02:00:00Z", subject: `Subject ${n}`, snippet: null, participants: [{ name: `P${n}`, address: `p${n}@x.test`, unread: false }],
  messageCount: 1, unreadCount: 0, starred: false, important: false, hasAttachments: false, attachmentNames: [], labelIds: [], muted: false, priority: 3, pinned: false,
});

describe("ConversationList with every conversation selected", () => {
  it("the buttons of one row act on that row only (BUG-614)", async () => {
    let items = [1, 2, 3].map(conversation);
    vi.spyOn(api, "get").mockImplementation((async (path: string) => path.startsWith("/api/v1/mail/conversations")
      ? path.includes("pinned") ? { items: [], nextCursor: null, total: 0, totalExact: true, sort: "date" } : { items, nextCursor: "c", total: 3400, totalExact: true, sort: "date" }
      : path.startsWith("/api/v1/mail/bulk-jobs") ? { id: "j", status: "DONE", total: 1, done: 1, error: null } : null) as typeof api.get);
    const post = vi.spyOn(api, "post").mockImplementation((async () => ({ id: "j", status: "DONE", total: 1, done: 1, error: null })) as typeof api.post);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [] } as unknown as Me;
    const qc = new QueryClient();
    render(
      <MemoryRouter><QueryClientProvider client={qc}><App><MeContext.Provider value={me}>
        <ConversationList scope={{ labelId: "inbox" }} systemKey="INBOX" labels={[]} title="Inbox" openThreadId={null} onOpen={() => undefined} />
      </MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    const selectAll = async () => {
      await screen.findByText("Subject 2");
      fireEvent.click(screen.getByLabelText("Select all conversations on this page"));
      fireEvent.click(await screen.findByText("Select all 3,400 conversations in this list"));
      expect(screen.getByText("All 3,400 conversations of this list are selected.")).toBeTruthy();
    };
    const row = (n: number) => within(screen.getByText(`Subject ${n}`).closest("li")!);

    await selectAll();
    fireEvent.click(row(2).getByLabelText("Delete"));
    await waitFor(() => expect(post).toHaveBeenCalled());
    expect(post.mock.calls).toEqual([["/api/v1/mail/actions", expect.objectContaining({ action: "trash", threadIds: ["t2"] })]]);

    // The selection's own button does what the notice says, and the notice stays while new mail comes in.
    post.mockClear();
    await waitFor(() => expect(screen.queryByText("All 3,400 conversations of this list are selected.")).toBeNull());
    await selectAll();
    items = [conversation(4), ...items];
    await qc.invalidateQueries();
    await screen.findByText("Subject 4");
    expect(screen.getByText("All 3,400 conversations of this list are selected.")).toBeTruthy();
    fireEvent.click(within(screen.getByLabelText("Conversation actions")).getByLabelText("Delete"));
    await waitFor(() => expect(post).toHaveBeenCalled());
    expect(post.mock.calls).toEqual([["/api/v1/mail/bulk-jobs", expect.objectContaining({ action: "trash", scopeLabelId: "inbox" })]]);
  }, 30_000);
});
