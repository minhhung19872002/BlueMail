import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import * as client from "../../api/client";
import type { Me, ThreadMessage } from "../../api/types";
import { MeContext } from "../../session";
import { useMailbox } from "../../store/mailbox";
import { Voting } from "./Voting";
import i18n from "../../i18n";
import "../../testCleanup";

vi.mock("../../config", () => ({ config: () => ({ apiBase: "" }) }));

window.matchMedia ??= ((q: string) => ({ matches: false, media: q, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as never;

afterEach(() => { vi.restoreAllMocks(); useMailbox.setState({ mailboxId: null }); });

const msg = (id: string, from: string, subject: string, votingOptions: string[] | null = null) =>
  ({ message: { id, from: { name: null, address: from }, subject, receivedAt: `2026-12-25T10:0${id}:00Z`, votingOptions, authResults: null }, attachments: [], rawUrl: "" }) as unknown as ThreadMessage;

function show(messages: ThreadMessage[], mailboxId: string | null) {
  useMailbox.setState({ mailboxId });
  vi.spyOn(client.api, "get").mockImplementation((async (path: string) =>
    path.endsWith("/mailboxes") ? [{ id: "box", email: "sales@x.test", name: "Sales", kind: "shared" }]
      : path.includes("from-options") ? [{ address: "me@x.test", name: "Me", kind: "primary" }, { address: "alias@x.test", name: "Me", kind: "alias" }, { address: "sales@x.test", name: "Sales", kind: "shared" }] : []) as typeof client.api.get);
  const me = { email: "me@x.test", domains: ["x.test"] } as unknown as Me;
  render(<QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><Voting request={messages[0]!} messages={messages} /></MeContext.Provider></App></QueryClientProvider>);
}

const ask = (from: string) => msg("1", from, "Plan", ["Yes", "No"]);
const voted = () => i18n.t("vote.youVoted", { option: "Yes" });

describe("voting buttons (BUG-679)", () => {
  it("know a vote sent from an alias or from the open shared mailbox", async () => {
    show([ask("an@x.test"), msg("2", "alias@x.test", "Yes: Plan")], null);
    expect(await screen.findByText(voted())).toBeTruthy();
    cleanup();
    vi.restoreAllMocks();
    show([ask("an@x.test"), msg("2", "sales@x.test", "Yes: Plan")], "box");
    expect(await screen.findByText(voted())).toBeTruthy();
  }, 30_000);

  it("show the tally to a shared mailbox that asked", async () => {
    show([ask("sales@x.test"), msg("2", "an@x.test", "Yes: Plan")], "box");
    expect(await screen.findByText("an@x.test")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Yes" })).toBeNull();
  }, 30_000);

  it("send in one mailbox, once, and leave no draft behind when it fails", async () => {
    const calls: string[] = [];
    let answer = () => undefined as void;
    const waiting = new Promise<void>((r) => { answer = r; });
    vi.stubGlobal("fetch", vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
      const url = String(input instanceof Request ? input.url : input);
      if (url.includes("/mail/") && !url.includes("options")) calls.push(`${init?.method ?? "GET"} ${url}`);
      if (url.includes("from-message")) await waiting;
      const bad = url.includes("/send");
      return new Response(JSON.stringify(bad ? { status: 500, title: "x" } : { success: true, data: { id: "d1", version: 1, state: {} } }),
        { status: bad ? 500 : 200, headers: { "Content-Type": "application/json" } });
    }));
    try {
      show([ask("an@x.test")], "box");
      const yes = await screen.findByRole("button", { name: "Yes" });
      fireEvent.click(yes);
      fireEvent.click(yes);
      await waitFor(() => expect(calls).toHaveLength(1));
      useMailbox.setState({ mailboxId: null }); // the person goes back to the own mailbox meanwhile
      answer();
      await waitFor(() => expect(calls.some((c) => c.startsWith("DELETE"))).toBe(true));
      expect(calls).toHaveLength(4);
      for (const c of calls) expect(c).toContain("mailboxId=box");
    } finally {
      vi.unstubAllGlobals();
    }
  }, 30_000);
});
