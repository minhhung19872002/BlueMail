import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act as reactAct, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { ConversationList } from "./ConversationList";
import { sendCommand } from "./shortcuts";
import { UndoHost } from "./undo";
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

  const show = (state: { items: ReturnType<typeof conversation>[]; second?: ReturnType<typeof conversation>[]; pinned?: ReturnType<typeof conversation>[] }, systemKey = "INBOX", openThread: string | null = null) => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => {
      if (!path.startsWith("/api/v1/mail/conversations")) return null;
      if (path.includes("pinned")) return { items: state.pinned ?? [], nextCursor: null, total: 0, totalExact: true, sort: "date" };
      const page2 = path.includes("cursor=c");
      return { items: page2 ? state.second ?? [] : state.items, nextCursor: !page2 && state.second?.length ? "c" : null, total: state.items.length + (state.second?.length ?? 0), totalExact: true, sort: "date" };
    }) as typeof api.get);
    const post = vi.spyOn(api, "post").mockImplementation((async () => ({ messages: 1, modseq: 1 })) as typeof api.post);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [] } as unknown as Me;
    const qc = new QueryClient();
    render(
      <MemoryRouter><QueryClientProvider client={qc}><App><MeContext.Provider value={me}>
        <ConversationList scope={{ labelId: "inbox" }} systemKey={systemKey} labels={[]} title="Inbox" openThreadId={openThread} onOpen={() => undefined} />
        <UndoHost enabled />
      </MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    return { post, qc };
  };

  it("deletes forever only after asking (BUG-646)", async () => {
    const { post } = show({ items: [1, 2].map(conversation) }, "TRASH");
    await screen.findByText("Subject 2");
    fireEvent.click(screen.getByLabelText("Select all conversations on this page"));
    fireEvent.click(await screen.findByText("Delete forever"));
    await screen.findAllByText(en.mail.deleteForeverTitle);
    expect(post).not.toHaveBeenCalled();
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-confirm-btns .ant-btn-dangerous")!);
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/actions", expect.objectContaining({ action: "deleteForever", threadIds: ["t1", "t2"] })));
  }, 30_000);

  it("the keyboard stays on its conversation when new mail comes in (BUG-616)", async () => {
    const state = { items: [1, 2, 3].map(conversation) };
    const { post, qc } = show(state);
    await screen.findByText("Subject 2");
    reactAct(() => sendCommand("next"));
    state.items = [conversation(4), ...state.items];
    await reactAct(async () => { await qc.invalidateQueries(); });
    await screen.findByText("Subject 4");
    state.items = [4, 1, 3].map(conversation);
    reactAct(() => sendCommand("trash"));
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/actions", expect.objectContaining({ action: "trash", threadIds: ["t2"] })));

    // After that the next one takes its place.
    await waitFor(() => expect(screen.queryByText("Subject 2")).toBeNull());
    post.mockClear();
    reactAct(() => sendCommand("trash"));
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/actions", expect.objectContaining({ threadIds: ["t3"] })));
  }, 30_000);

  it("goes back a page when the last page was emptied (BUG-617)", async () => {
    const state = { items: [1, 2].map(conversation), second: [conversation(3)] };
    const { qc } = show(state);
    await screen.findByText("Subject 2");
    fireEvent.click(screen.getByLabelText("Older"));
    await screen.findByText("Subject 3");
    state.second = [];
    await reactAct(async () => { await qc.invalidateQueries(); });
    await screen.findByText("Subject 1");
  }, 30_000);

  it("without conversations a row is one message: opened, changed and dragged alone (BUG-618)", async () => {
    const one = (n: number) => ({ ...conversation(n), threadId: "t1", messageId: `m${n}` });
    vi.spyOn(api, "get").mockImplementation((async (path: string) => path.startsWith("/api/v1/mail/conversations")
      ? { items: path.includes("pinned") ? [] : [1, 2, 3].map(one), nextCursor: path.includes("pinned") ? null : "c", total: 3400, totalExact: true, sort: "date" } : null) as typeof api.get);
    const post = vi.spyOn(api, "post").mockImplementation((async () => ({ id: "j", status: "DONE", total: 1, done: 1, messages: 1, modseq: 1 })) as typeof api.post);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [] } as unknown as Me;
    const opened = vi.fn();
    render(
      <MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}>
        <ConversationList scope={{ labelId: "inbox" }} systemKey="INBOX" labels={[]} title="Inbox" openThreadId="t1" openMessageId="m2" onOpen={opened} />
      </MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    const row = async (n: number) => (await screen.findByText(`Subject ${n}`)).closest("li")!;

    expect([(await row(1)).className.includes("bm-open"), (await row(2)).className.includes("bm-open")]).toEqual([false, true]);
    fireEvent.click(screen.getByText("Subject 3"));
    expect(opened).toHaveBeenCalledWith("t1", "m3", "m3");
    let dragged = "";
    fireEvent.dragStart(await row(3), { dataTransfer: { setData: (_: string, d: string) => { dragged = d; }, effectAllowed: "" } });
    expect(JSON.parse(dragged)).toEqual({ messageIds: ["m3"] });
    fireEvent.click(within(await row(2)).getByLabelText("Delete"));
    await waitFor(() => expect(post).toHaveBeenCalledTimes(1));
    expect(post.mock.calls[0]![1]).toMatchObject({ action: "trash", messageIds: ["m2"] });
    expect(post.mock.calls[0]![1]).not.toHaveProperty("threadIds");

    // The box of one row does not check the others of its conversation; "all of the list" are messages as well.
    fireEvent.click(within(await row(1)).getByRole("checkbox"));
    expect(document.querySelectorAll("li.bm-checked")).toHaveLength(1);
    fireEvent.click(screen.getByLabelText("Select all conversations on this page"));
    fireEvent.click(await screen.findByText("Select all 3,400 conversations in this list"));
    fireEvent.click(within(screen.getByLabelText("Conversation actions")).getByLabelText("Delete"));
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/bulk-jobs", expect.objectContaining({ action: "trash", messagesOnly: true })));
  }, 30_000);

  it("a shortcut acts on the row last clicked or reached with Tab, not on the first one", async () => {
    const { post } = show({ items: [1, 2, 3].map(conversation) });
    const row = (await screen.findByText("Subject 3")).closest("button")!;
    reactAct(() => row.focus());
    reactAct(() => { sendCommand("trash"); });
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/actions", expect.objectContaining({ action: "trash", threadIds: ["t3"] })));
  }, 30_000);

  it("and on a pinned one, when that is where the keyboard is", async () => {
    const { post } = show({ items: [1, 2].map(conversation), pinned: [{ ...conversation(9), pinned: true }] });
    const row = (await screen.findByText("Subject 9")).closest("button")!;
    reactAct(() => row.focus());
    reactAct(() => { sendCommand("archive"); });
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/actions", expect.objectContaining({ action: "archive", threadIds: ["t9"] })));
  }, 30_000);

  it("a shortcut acts on the ticked conversations although another one is open beside the list", async () => {
    const { post } = show({ items: [1, 2, 3].map(conversation) }, "INBOX", "t1");
    await screen.findByText("Subject 3");
    reactAct(() => { sendCommand("trash"); });
    expect(post, "nothing ticked: the reading pane's own").not.toHaveBeenCalled();
    const ticks = screen.getAllByLabelText("Select conversation");
    fireEvent.click(ticks[1]!);
    fireEvent.click(ticks[2]!);
    reactAct(() => { sendCommand("trash"); });
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/actions", expect.objectContaining({ action: "trash", threadIds: ["t2", "t3"] })));
  }, 30_000);

  it("\"select all\" ticks the pinned conversations above the list too", async () => {
    const pinned = { ...conversation(9), pinned: true };
    const { post } = show({ items: [pinned, ...[1, 2].map(conversation)], pinned: [pinned] });
    await screen.findByText("Subject 9");
    await screen.findByText("Subject 2");
    expect(screen.getByText("1–3 of 3")).toBeTruthy();
    fireEvent.click(screen.getByLabelText("Select all conversations on this page"));
    expect(screen.getAllByLabelText<HTMLInputElement>("Select conversation").map((x) => x.checked)).toEqual([true, true, true]);
    expect(document.querySelector(".bm-select-all"), "nothing more to select").toBeNull();
    fireEvent.click(within(screen.getByLabelText("Conversation actions")).getByLabelText("Delete"));
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/actions", expect.objectContaining({ action: "trash", threadIds: ["t9", "t1", "t2"] })));
  }, 30_000);

  it("undo takes back the last action that was done: not one that failed, nor an older one", async () => {
    const { post } = show({ items: [1, 2, 3].map(conversation) });
    const focus = async (n: number) => { const row = (await screen.findByText(`Subject ${n}`)).closest("button")!; reactAct(() => row.focus()); };
    const undone = async (action: string, id: string) => {
      post.mockClear();
      reactAct(() => { sendCommand("undo"); });
      await waitFor(() => expect(post).toHaveBeenCalledTimes(1));
      expect(post.mock.calls[0]).toEqual(["/api/v1/mail/actions", expect.objectContaining({ action, threadIds: [id] })]);
    };
    await focus(1);
    reactAct(() => { sendCommand("star"); });
    await waitFor(() => expect(post).toHaveBeenCalledTimes(1));

    await focus(2);
    post.mockRejectedValueOnce(new Error("no"));
    reactAct(() => { sendCommand("trash"); });
    await screen.findByText(en.errors.actionFailed);
    await undone("unstar", "t1");

    // By a row's own button, after a shortcut on another one.
    post.mockClear();
    reactAct(() => { sendCommand("star"); });
    await waitFor(() => expect(post).toHaveBeenCalledTimes(1));
    fireEvent.click(within(screen.getByText("Subject 3").closest("li")!).getByLabelText("Delete"));
    await waitFor(() => expect(post).toHaveBeenCalledTimes(2));
    await undone("untrash", "t3");
  }, 30_000);
});
