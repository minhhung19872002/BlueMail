import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act as reactAct, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api, ApiError } from "../../api/client";
import type { LabelSummary, Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { useMailbox } from "../../store/mailbox";
import { useMailTargets } from "../../store/mailTarget";
import { composeApi } from "../compose/composeApi";
import { useCompose } from "../compose/composeStore";
import { mailKeys } from "./mailApi";
import { sendCommand } from "./shortcuts";
import { ThreadView } from "./ThreadView";
import "../../i18n";
import "../../testCleanup";

afterEach(() => vi.restoreAllMocks());

const labels = ["TRASH", "SPAM", "DRAFTS"].map((key) => ({ id: key, systemKey: key, name: key })) as unknown as LabelSummary[];
const message = (id: string, seen: boolean, labelIds: string[] = []) => ({
  message: {
    id, threadId: "t1", from: { name: "An", address: "an@x.test" }, to: [], cc: [], bcc: [], replyTo: [], subject: "Plan", snippet: null, receivedAt: "2026-12-24T02:00:00Z", sentAt: null,
    seen, starred: false, important: false, labelIds, authResults: null, listUnsubscribe: null, votingOptions: null, priority: 3,
  },
  attachments: [], rawUrl: "/raw",
});

async function open(markAsRead: string, first: ReturnType<typeof message>[], only?: string, systemKey = "INBOX", onClose = () => undefined as void) {
  let messages = first;
  vi.spyOn(api, "get").mockImplementation((async (path: string) =>
    path === "/api/v1/mail/threads/t1" ? { threadId: "t1", subject: "Plan", muted: false, pinned: false, messages }
      : path.includes("/body") ? { htmlDocument: null, text: "hello", hasRemoteImages: false, remoteImagesShown: false, senderTrusted: false, calendar: null, zipUrl: null }
        : path.includes("from-options") ? [{ address: "me@x.test", name: "Me", kind: "primary" }, { address: "alias@x.test", name: "Me", kind: "alias" }]
        : path === "/api/v1/me/settings" ? { markAsRead, markAsReadSeconds: 1, theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 5 } : []) as typeof api.get);
  const post = vi.spyOn(api, "post").mockImplementation((async () => ({ messages: 1, modseq: 1 })) as typeof api.post);
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
  const qc = new QueryClient();
  const view = render(
    <MemoryRouter><QueryClientProvider client={qc}><App><MeContext.Provider value={me}>
      <ThreadView threadId="t1" messageId={only} labels={labels} systemKey={systemKey} onClose={onClose} />
    </MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  await screen.findByRole("heading", { name: "Plan" });
  const change = async (next: ReturnType<typeof message>[]) => {
    messages = next;
    await reactAct(async () => { await qc.invalidateQueries({ queryKey: mailKeys.thread("t1") }); });
  };
  const marked = () => post.mock.calls.filter(([, b]) => (b as { action?: string } | undefined)?.action === "markRead").length;
  return { view, change, marked, post };
}

const settle = (ms: number) => reactAct(async () => { await new Promise((r) => setTimeout(r, ms)); });

describe("ThreadView marks mail as read", () => {
  it("but not what the person has just marked unread (BUG-615)", async () => {
    for (const mode of ["IMMEDIATE", "DELAY", "ON_LEAVE"]) {
      const { view, change, marked } = await open(mode, [message("m1", true)]);
      await settle(100);
      await change([message("m1", false)]); // "Mark as unread" in the ribbon or on another device
      await settle(1300);
      view.unmount();
      expect(marked(), mode).toBe(0);
      vi.restoreAllMocks();
    }
  }, 30_000);

  it("and also mail that arrives while the conversation is open", async () => {
    const { change, marked } = await open("IMMEDIATE", [message("m1", false)]);
    await waitFor(() => expect(marked()).toBe(1));
    await change([message("m1", true)]);
    await change([message("m1", true), message("m2", false)]);
    await waitFor(() => expect(marked()).toBe(2));
  }, 30_000);

  it("without folding what is being read, nor when an answer arrives", async () => {
    const opened = () => document.querySelectorAll(".bm-msg").length;
    const { change } = await open("NEVER", [message("m1", false), message("m2", false), message("m3", true)]);
    expect(opened()).toBe(3);
    await change([message("m1", true), message("m2", true), message("m3", true)]);
    await settle(100);
    expect(opened(), "marked read").toBe(3);
    fireEvent.click(document.querySelector(".bm-msg-from")!); // folded by the person
    expect(opened(), "folded").toBe(2);
    await change([message("m1", true), message("m2", true), message("m3", true), message("m4", true)]);
    await waitFor(() => expect(opened(), "m2, m3 and the new m4").toBe(3));
  }, 30_000);

  it("when it is left, unless the person chose Mark as unread", async () => {
    const left = await open("ON_LEAVE", [message("m1", false)]);
    await settle(100);
    expect(left.marked()).toBe(0);
    left.view.unmount();
    expect(left.marked()).toBe(1);
    vi.restoreAllMocks();

    const kept = await open("ON_LEAVE", [message("m1", false)]);
    await settle(100);
    fireEvent.click(screen.getByLabelText("Mark as unread"));
    await settle(100);
    kept.view.unmount();
    expect(kept.marked()).toBe(0);
  }, 30_000);

  it("shows and changes one message alone when the list has no conversations (BUG-618)", async () => {
    const { post } = await open("IMMEDIATE", [message("m1", false), message("m2", false)], "m1");
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/actions", { action: "markRead", messageIds: ["m1"] }));
    expect(document.querySelectorAll(".bm-msg, .bm-msg-collapsed")).toHaveLength(1);
    fireEvent.click(screen.getByLabelText("Delete"));
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/actions", expect.objectContaining({ action: "trash", messageIds: ["m1"] })));
  }, 30_000);

  it("leaves out deleted messages and spam until they are asked for (BUG-629)", async () => {
    const shown = () => document.querySelectorAll(".bm-msg, .bm-msg-collapsed").length;
    const { change, marked, view } = await open("IMMEDIATE", [message("m1", true), message("m2", true), message("m3", false, ["SPAM"])]);
    expect(shown()).toBe(2);
    await settle(100);
    expect(marked(), "the spam was not seen").toBe(0);
    await change([message("m1", true), message("m2", true, ["TRASH"]), message("m3", false, ["SPAM"])]);
    await waitFor(() => expect(shown()).toBe(1));
    fireEvent.click(screen.getByText("Show 2 deleted or spam messages"));
    expect(shown()).toBe(3);
    view.unmount();
    vi.restoreAllMocks();

    await open("NEVER", [message("m1", true), message("m2", true, ["TRASH"])], undefined, "TRASH");
    expect(shown(), "in Trash").toBe(2);
    expect(screen.queryByText(/deleted or spam/)).toBeNull();
  }, 30_000);

  it("answers the last mail, not the answer begun as a draft, which is written on", async () => {
    const draft = message("m2", true, ["DRAFTS"]);
    Object.assign(draft.message, { draft: true, from: { name: "Me", address: "me@x.test" } });
    await open("NEVER", [message("m1", true), draft]);
    const asked = vi.spyOn(composeApi, "fromMessage").mockReturnValue(new Promise(() => undefined));
    sendCommand("reply");
    expect(asked).toHaveBeenCalledWith("m1", "reply");
    const byMessage = vi.spyOn(composeApi, "byMessage").mockResolvedValue({ id: "d1" } as Awaited<ReturnType<typeof composeApi.byMessage>>);
    fireEvent.click(await screen.findByText(en.compose.editDraft));
    await waitFor(() => expect(useCompose.getState().windows.map((w) => w.draftId)).toEqual(["d1"]));
    expect(byMessage).toHaveBeenCalledWith("m2");
    useCompose.setState({ windows: [] });
  }, 30_000);

  it("leaves the shortcuts to the conversations ticked in the list", async () => {
    const { post } = await open("NEVER", [message("m1", true)]);
    const list = { rows: { threadIds: ["t2"] }, count: 1, messageIds: ["m9"], unread: false, starred: false, pinned: false, leave: () => undefined };
    reactAct(() => useMailTargets.getState().setList(list));
    reactAct(() => { sendCommand("trash"); });
    await settle(50);
    expect(post).not.toHaveBeenCalled();
    reactAct(() => useMailTargets.getState().setList(null));
    reactAct(() => { sendCommand("trash"); });
    await waitFor(() => expect(post).toHaveBeenCalledWith("/api/v1/mail/actions", expect.objectContaining({ action: "trash", threadIds: ["t1"] })));
  }, 30_000);

  it("knows mail sent from an alias as the person's own (BUG-681)", async () => {
    const menu = async (from: string) => {
      const m = message("m1", true);
      m.message.from = { name: "Me", address: from };
      const { view } = await open("NEVER", [m]);
      await settle(100);
      const buttons = screen.getAllByLabelText("More");
      fireEvent.click(buttons[buttons.length - 1]!);
      await screen.findByText("Reply all", { selector: ".ant-dropdown-menu-title-content" });
      const found = { recall: !!screen.queryByText("Recall this message"), block: !!screen.queryByText(`Block ${from}`) };
      view.unmount();
      vi.restoreAllMocks();
      return found;
    };
    expect(await menu("alias@x.test")).toEqual({ recall: true, block: false });
    expect(await menu("an@x.test")).toEqual({ recall: false, block: true });
  }, 30_000);

  it("offers rules, blocking and tasks for the own mailbox only (BUG-683)", async () => {
    const entries = async (mailboxId: string | null) => {
      useMailbox.setState({ mailboxId });
      const { view } = await open("NEVER", [message("m1", true)]);
      await settle(100);
      const buttons = screen.getAllByLabelText("More");
      fireEvent.click(buttons[buttons.length - 1]!);
      await screen.findByText("Reply all", { selector: ".ant-dropdown-menu-title-content" });
      const text = document.body.textContent ?? "";
      view.unmount();
      vi.restoreAllMocks();
      return ["Block an@x.test", en.mail.rules.menu, en.tasks.addFromMail].map((x) => text.includes(x));
    };
    try {
      expect(await entries(null)).toEqual([true, true, true]);
      expect(await entries("box")).toEqual([false, false, false]);
    } finally {
      useMailbox.setState({ mailboxId: null });
    }
  }, 30_000);

  it("says why a draft of another mail program cannot be continued, and how to get a copy of it", async () => {
    const draft = message("m1", true, ["DRAFTS"]);
    Object.assign(draft.message, { draft: true, from: { name: "Me", address: "me@x.test" } });
    await open("NEVER", [draft]);
    vi.spyOn(composeApi, "byMessage").mockRejectedValue(new ApiError(404, "draft_not_found", "Draft not found."));
    fireEvent.click(await screen.findByText(en.compose.editDraft));
    await screen.findByText(`${en.compose.draftElsewhere} ${en.compose.draftElsewhereCopy.replace("{action}", en.mail.resend)}`);
    expect(screen.queryByText(en.errors.actionFailed)).toBeNull();
  }, 30_000);
});

it("an action answered after the conversation was left does not close what was opened since", async () => {
  const close = vi.fn();
  const { view, post } = await open("NEVER", [message("m1", true)], undefined, "INBOX", close);
  let answer: () => void = () => undefined;
  post.mockImplementation((() => new Promise((r) => { answer = () => r({ messages: 1, modseq: 2 }); })) as never);
  reactAct(() => sendCommand("archive"));
  await waitFor(() => expect(post).toHaveBeenCalled());
  view.unmount(); // another conversation, or the calendar
  answer();
  await settle(200);
  expect(close).not.toHaveBeenCalled();
}, 30_000);
