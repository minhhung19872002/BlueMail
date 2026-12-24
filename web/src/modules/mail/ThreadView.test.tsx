import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act as reactAct, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import { MeContext } from "../../session";
import { mailKeys } from "./mailApi";
import { ThreadView } from "./ThreadView";
import "../../i18n";
import "../../testCleanup";

afterEach(() => vi.restoreAllMocks());

const message = (id: string, seen: boolean) => ({
  message: {
    id, threadId: "t1", from: { name: "An", address: "an@x.test" }, to: [], cc: [], bcc: [], replyTo: [], subject: "Plan", snippet: null, receivedAt: "2026-12-24T02:00:00Z", sentAt: null,
    seen, starred: false, important: false, labelIds: [], authResults: null, listUnsubscribe: null, votingOptions: null, priority: 3,
  },
  attachments: [], rawUrl: "/raw",
});

async function open(markAsRead: string, first: ReturnType<typeof message>[], only?: string) {
  let messages = first;
  vi.spyOn(api, "get").mockImplementation((async (path: string) =>
    path === "/api/v1/mail/threads/t1" ? { threadId: "t1", subject: "Plan", muted: false, pinned: false, messages }
      : path.includes("/body") ? { htmlDocument: null, text: "hello", hasRemoteImages: false, remoteImagesShown: false, senderTrusted: false, calendar: null, zipUrl: null }
        : path === "/api/v1/me/settings" ? { markAsRead, markAsReadSeconds: 1, theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 5 } : []) as typeof api.get);
  const post = vi.spyOn(api, "post").mockImplementation((async () => ({ messages: 1, modseq: 1 })) as typeof api.post);
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
  const qc = new QueryClient();
  const view = render(
    <MemoryRouter><QueryClientProvider client={qc}><App><MeContext.Provider value={me}>
      <ThreadView threadId="t1" messageId={only} labels={[]} systemKey="INBOX" onClose={() => undefined} />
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
});
