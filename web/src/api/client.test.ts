import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("../config", () => ({ config: () => ({ apiBase: "" }) }));

import { useMailbox } from "../store/mailbox";
import { useCompose } from "../modules/compose/composeStore";
import { composeApi, emptyDraft } from "../modules/compose/composeApi";
import { emptyOwnTrash } from "../modules/mail/mailApi";
import "../i18n";
import { offlineMail } from "../offline/instance";
import { api, network } from "./client";

const calls: string[] = [];
beforeEach(() => {
  calls.length = 0;
  vi.stubGlobal("fetch", (url: string, init: RequestInit) => {
    calls.push(`${init.method ?? "GET"} ${url}`);
    const data = url.startsWith("/api/v1/mail/labels") ? { labels: [{ id: url.includes("mailboxId") ? "team-trash" : "own-trash", systemKey: "TRASH", total: 3 }] } : { id: "d1", version: 1 };
    return Promise.resolve(new Response(JSON.stringify({ success: true, data }), { status: 200 }));
  });
  useMailbox.getState().setMailbox("team");
});

describe("calls while a shared mailbox is open", () => {
  it("the offline copy syncs and sends with the person's own mailbox (BUG-538)", async () => {
    await network.get("/api/v1/mail/changes?sinceModseq=5");
    await network.post("/api/v1/mail/drafts", { draftId: null });
    await api.get("/api/v1/mail/labels");
    expect(calls).toEqual(["GET /api/v1/mail/changes?sinceModseq=5", "POST /api/v1/mail/drafts", "GET /api/v1/mail/labels?mailboxId=team"]);
  });

  it("a compose window keeps the mailbox it was opened in (BUG-539)", async () => {
    useMailbox.getState().setMailbox(null);
    useCompose.getState().open({ initial: emptyDraft() });
    useMailbox.getState().setMailbox("team");
    useCompose.getState().open({ initial: emptyDraft() });
    for (const w of useCompose.getState().windows) {
      await composeApi.in(w.mailboxId).save(null, null, emptyDraft());
      await composeApi.in(w.mailboxId).send("d1", { undoSeconds: 5 });
    }
    expect(calls).toEqual([
      "POST /api/v1/mail/drafts", "POST /api/v1/mail/drafts/d1/send",
      "POST /api/v1/mail/drafts?mailboxId=team", "POST /api/v1/mail/drafts/d1/send?mailboxId=team",
    ]);
  });

  it("emptying Trash at sign-out never touches the shared mailbox (BUG-540)", async () => {
    const body = vi.fn();
    const inner = fetch;
    vi.stubGlobal("fetch", (url: string, init: RequestInit) => {
      if (init.body) body(JSON.parse(init.body as string));
      return inner(url, init);
    });
    await emptyOwnTrash();
    expect(calls).toEqual(["GET /api/v1/mail/labels", "POST /api/v1/mail/bulk-jobs"]);
    expect(body).toHaveBeenCalledWith({ action: "deleteForever", scopeLabelId: "own-trash" });
  });
});

describe("calls without a connection", () => {
  it("what the offline copy cannot do says so instead of an empty notice (BUG-603)", async () => {
    vi.stubGlobal("fetch", () => Promise.reject(new TypeError("Failed to fetch")));
    vi.spyOn(offlineMail, "usable", "get").mockReturnValue(true);
    vi.spyOn(offlineMail, "write").mockResolvedValue(undefined);
    await expect(api.post("/api/v1/mail/signatures", {})).rejects.toMatchObject({ code: "offline", title: "This needs a connection. You are offline." });
    vi.restoreAllMocks();
    offlineMail.setOffline(false);
  });
});
