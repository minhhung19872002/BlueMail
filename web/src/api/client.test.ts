import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("../config", () => ({ config: () => ({ apiBase: "" }) }));

import { useMailbox } from "../store/mailbox";
import { useCompose } from "../modules/compose/composeStore";
import { composeApi, emptyDraft } from "../modules/compose/composeApi";
import { emptyOwnTrash } from "../modules/mail/mailApi";
import "../i18n";
import { offlineMail } from "../offline/instance";
import { api, ApiError, network } from "./client";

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

describe("the same thing asked twice", () => {
  it("a double click saves once, and shows the one answer (BUG-611)", async () => {
    const contact = { displayName: "Lan" };
    const [a, b] = await Promise.all([api.post("/api/v1/contacts", contact), api.post("/api/v1/contacts", { ...contact })]);
    expect(calls).toHaveLength(1);
    expect(b).toEqual(a);
    await api.post("/api/v1/contacts", contact); // asked again later: on purpose
    expect(calls).toHaveLength(2);
  });

  it("star, unstar, star are three changes, and two new messages two drafts", async () => {
    const act = (action: string) => api.post("/api/v1/mail/actions", { action, threadIds: ["t"] });
    await Promise.all([act("star"), act("unstar"), act("star")]);
    expect(calls).toHaveLength(3);
    const draft = () => api.post("/api/v1/mail/drafts", { draftId: null });
    await Promise.all([draft(), draft()]);
    expect(calls).toHaveLength(5);
  });

  it("a refused one can be tried again", async () => {
    const works = fetch;
    vi.stubGlobal("fetch", () => Promise.resolve(new Response("{}", { status: 500 })));
    const both = await Promise.allSettled([api.post("/api/v1/tasks", { title: "x" }), api.post("/api/v1/tasks", { title: "x" })]);
    expect(both.map((r) => r.status)).toEqual(["rejected", "rejected"]);
    vi.stubGlobal("fetch", works);
    await expect(api.post("/api/v1/tasks", { title: "x" })).resolves.toBeDefined();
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

describe("a file that is refused", () => {
  const refused = (body: string | null) => { vi.stubGlobal("fetch", async () => new Response(body, { status: 409, statusText: "" })); return api.blob("/api/v1/contacts/export").catch((e: unknown) => e as ApiError); };

  it("says why, as other calls do (HTTP/2 has no status text: the notice was empty)", async () => {
    const e = await refused(JSON.stringify({ success: false, code: "too_many", title: "There are too many rows for one file.", errors: [] }));
    expect(e).toMatchObject({ status: 409, code: "too_many", title: "There are too many rows for one file." });
  });

  it("and says that something went wrong when no reason came with it", async () => {
    expect(await refused(null)).toMatchObject({ status: 409, code: "http_409", title: "Something went wrong. Please try again." });
    expect(await refused("<html>Bad gateway</html>")).toMatchObject({ title: "Something went wrong. Please try again." });
  });
});
