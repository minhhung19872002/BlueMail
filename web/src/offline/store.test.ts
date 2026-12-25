import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { ConversationPage, ConversationSummary, MessageBody, Thread } from "../api/types";
import { MemoryBackend } from "./backend";
import { OfflineMail, setDeviceOffline, type Net, type ServerRefusal } from "./store";

const INBOX = "00000000-0000-0000-0000-00000000000a";
const TRASH = "00000000-0000-0000-0000-00000000000b";
const SPAM = "00000000-0000-0000-0000-00000000005a";
const SENT = "00000000-0000-0000-0000-00000000005e";
const PRIMARY = "00000000-0000-0000-0000-00000000000c";
const KEY = btoa(String.fromCharCode(...new Uint8Array(32).map((_, i) => i + 1)));

function uuid(n: number) {
  return `00000000-0000-0000-0000-${String(n).padStart(12, "0")}`;
}

function item(n: number, daysAgo: number, subject: string, body: string) {
  const threadId = uuid(1000 + n);
  const messageId = uuid(2000 + n);
  const at = new Date(Date.now() - daysAgo * 86_400_000).toISOString();
  const summary = {
    threadId, latestMessageId: messageId, lastMessageAt: at, subject, snippet: body.slice(0, 20), participants: [{ name: "An", address: "an@doitac.test", unread: true }],
    messageCount: 1, unreadCount: 1, starred: false, important: false, hasAttachments: false, attachmentNames: [], labelIds: [INBOX], muted: false, priority: 3, pinned: false,
  } as unknown as ConversationSummary;
  const thread = {
    threadId, subject, muted: false, pinned: false,
    messages: [{ message: { id: messageId, threadId, subject, seen: false, starred: false, important: false, labelIds: [INBOX] }, attachments: [], rawUrl: "" }],
  } as unknown as Thread;
  const bodies: Record<string, MessageBody> = { [messageId]: { htmlDocument: null, text: body, hasRemoteImages: false, remoteImagesShown: false, senderTrusted: false, calendar: null, zipUrl: null } };
  return { summary, thread, bodies };
}

class FakeServer implements Net {
  items = [item(1, 1, "Hop dong", "Gia 100 trieu"), item(2, 3, "Bao cao quy", "So lieu quy ba"), item(3, 20, "Cu", "Thu cu")];
  modseq = 10;
  session = "s1";
  allowed = true;
  posts: { path: string; body: unknown }[] = [];
  refuse = new Set<string>();
  /** Paths answered 500 (the server in trouble, e.g. a full disk), not a refusal. */
  trouble = new Set<string>();
  changes: { changed: { id: string; threadId: string }[]; removed: string[] } = { changed: [], removed: [] };
  down = false;
  docs: Record<string, unknown> = {
    "/api/v1/me": { id: "u1", email: "lan@bluemail.test" },
    "/api/v1/me/settings": { hoverActions: [] },
    "/api/v1/mail/labels": { mailboxId: "m", usedBytes: 0, quotaBytes: 0, labels: [{ id: INBOX, systemKey: "INBOX" }, { id: TRASH, systemKey: "TRASH" }, { id: SPAM, systemKey: "SPAM" }, { id: SENT, systemKey: "SENT" }] },
  };

  get<T>(path: string): Promise<T> {
    if (this.down) return Promise.reject(new TypeError("Failed to fetch"));
    const url = new URL(path, "http://x");
    if (url.pathname === "/api/v1/me/offline") return Promise.resolve({ allowed: this.allowed, key: this.allowed ? KEY : null, session: this.session } as T);
    const doc = this.docs[url.pathname];
    if (doc) return Promise.resolve(structuredClone(doc) as T);
    if (url.pathname === "/api/v1/mail/changes") return Promise.resolve({ highestModseq: this.modseq, tooOld: false, ...this.changes } as T);
    if (url.pathname === "/api/v1/mail/offline/package") {
      const ids = url.searchParams.getAll("threadIds");
      const days = Number(url.searchParams.get("days"));
      const items = ids.length > 0
        ? this.items.filter((i) => ids.includes(i.summary.threadId))
        : this.items.filter((i) => Date.parse(i.summary.lastMessageAt) > Date.now() - days * 86_400_000);
      return Promise.resolve({ items: structuredClone(items), nextCursor: null, highestModseq: this.modseq } as T);
    }
    return Promise.reject({ status: 404, code: "not_found" } satisfies ServerRefusal);
  }

  post<T>(path: string, body: unknown): Promise<T> {
    if (this.down) return Promise.reject(new TypeError("Failed to fetch"));
    this.posts.push({ path, body });
    if (this.refuse.has(path)) return Promise.reject({ status: 404, code: "not_found" } satisfies ServerRefusal);
    if (this.trouble.has(path)) return Promise.reject({ status: 500, code: "internal" } satisfies ServerRefusal);
    if (path === "/api/v1/mail/drafts") return Promise.resolve({ id: "server-draft" } as T);
    return Promise.resolve({} as T);
  }

  delete<T>(): Promise<T> {
    return Promise.resolve(true as T);
  }
}

async function started(server = new FakeServer(), backend = new MemoryBackend(), limit = 500 * 1024 * 1024) {
  const offline = new OfflineMail(backend, server, () => Promise.resolve(limit));
  await offline.start();
  await offline.remember("/api/v1/mail/labels", { mailboxId: "m", usedBytes: 0, quotaBytes: 0, labels: [{ id: INBOX, systemKey: "INBOX" }, { id: TRASH, systemKey: "TRASH" }, { id: SPAM, systemKey: "SPAM" }, { id: SENT, systemKey: "SENT" }] });
  return { offline, server, backend };
}

const list = async (o: OfflineMail, q: string) => (await o.read(q)) as ConversationPage;

describe("offline mail", () => {
  beforeEach(() => setDeviceOffline({ enabled: true, days: 7 }));
  afterEach(() => vi.unstubAllGlobals());

  it("keeps the chosen days, answers lists, threads, bodies and search, and stores nothing in the clear", async () => {
    const { offline, backend } = await started();
    const inbox = await list(offline, `/api/v1/mail/conversations?labelId=${INBOX}&limit=50`);
    expect(inbox.items.map((i) => i.subject)).toEqual(["Hop dong", "Bao cao quy"]);
    const thread = (await offline.read(`/api/v1/mail/threads/${uuid(1001)}`)) as Thread;
    expect(thread.subject).toBe("Hop dong");
    expect(await offline.read("/api/v1/me")).toEqual({ id: "u1", email: "lan@bluemail.test" }); // kept by the sync itself
    expect(((await offline.read(`/api/v1/mail/messages/${uuid(2001)}/body`)) as MessageBody).text).toBe("Gia 100 trieu");
    expect((await list(offline, "/api/v1/mail/conversations?view=all&q=trieu")).items.map((i) => i.subject)).toEqual(["Hop dong"]);
    expect((await list(offline, "/api/v1/mail/conversations?view=all&q=from:an%40doitac")).total).toBe(2);
    // Accents aside, whichever side has them (BUG-751).
    expect((await list(offline, `/api/v1/mail/conversations?view=all&q=${encodeURIComponent("triệu")}`)).total).toBe(1);
    expect((await list(offline, `/api/v1/mail/conversations?view=all&q=${encodeURIComponent("subject:Hợp")}`)).total).toBe(1);
    expect(await offline.read(`/api/v1/mail/threads/${uuid(1001)}?mailboxId=other`)).toBeUndefined();

    // The inbox tabs ask for category:<tab>; in:<system label> works too (SearchQuery).
    const SOCIAL = uuid(9);
    await offline.remember("/api/v1/mail/labels", { mailboxId: "m", usedBytes: 0, quotaBytes: 0, labels: [{ id: INBOX, systemKey: "INBOX" }, { id: TRASH, systemKey: "TRASH" }, { id: PRIMARY, systemKey: "CATEGORY_PRIMARY" }, { id: SOCIAL, systemKey: "CATEGORY_SOCIAL" }] });
    await offline.write("POST", "/api/v1/mail/actions", { action: "addLabel", labelId: PRIMARY, threadIds: [uuid(1002)] });
    // Mail in no tab (imported, moved back to the inbox) is in Primary too, as on the server; another tab's mail is not.
    expect((await list(offline, `/api/v1/mail/conversations?labelId=${INBOX}&q=category%3Aprimary`)).items.map((i) => i.subject)).toEqual(["Hop dong", "Bao cao quy"]);
    await offline.write("POST", "/api/v1/mail/actions", { action: "addLabel", labelId: SOCIAL, threadIds: [uuid(1001)] });
    expect((await list(offline, `/api/v1/mail/conversations?labelId=${INBOX}&q=category%3Aprimary`)).items.map((i) => i.subject)).toEqual(["Bao cao quy"]);
    expect((await list(offline, `/api/v1/mail/conversations?labelId=${INBOX}&q=category%3Asocial`)).items.map((i) => i.subject)).toEqual(["Hop dong"]);
    expect((await list(offline, "/api/v1/mail/conversations?view=all&q=in%3Atrash")).total).toBe(0);

    const stored = JSON.stringify(await backend.get("threads", uuid(1001)), (_, v: unknown) => (v instanceof ArrayBuffer ? new TextDecoder().decode(v) : v));
    expect(stored).not.toContain("Hop dong");
    expect(stored).not.toContain("trieu");
  });

  it("acts offline at once, queues, and sends in order when back; the server wins a conflict", async () => {
    const { offline, server } = await started();
    server.down = true;
    await offline.write("POST", "/api/v1/mail/actions", { action: "markRead", threadIds: [uuid(1001)] });
    await offline.write("POST", "/api/v1/mail/actions", { action: "trash", threadIds: [uuid(1002)] });
    expect(offline.snapshot().pending).toBe(2);
    expect((await list(offline, `/api/v1/mail/conversations?labelId=${INBOX}`)).items.map((i) => [i.subject, i.unreadCount])).toEqual([["Hop dong", 0]]);
    expect((await list(offline, `/api/v1/mail/conversations?labelId=${TRASH}`)).items.map((i) => i.subject)).toEqual(["Bao cao quy"]);

    await offline.replay();
    expect(offline.snapshot().pending).toBe(2); // still no connection: nothing lost

    server.down = false;
    server.refuse.add("/api/v1/mail/actions");
    await offline.replay();
    expect(server.posts.map((p) => (p.body as { action: string }).action)).toEqual(["markRead", "trash"]);
    expect(offline.snapshot()).toMatchObject({ pending: 0, conflicts: 2 });

    // The server's state comes back with the next sync.
    server.modseq = 11;
    server.changes = { changed: [{ id: uuid(2002), threadId: uuid(1002) }], removed: [] };
    await offline.sync();
    expect((await list(offline, `/api/v1/mail/conversations?labelId=${INBOX}`)).items.map((i) => i.subject)).toContain("Bao cao quy");
  });

  it("restores, moves and deletes only what is in Trash of a conversation, as the server (BUG-620)", async () => {
    const server = new FakeServer();
    const both = server.items[0]!;
    const second = structuredClone(both.thread.messages[0]!);
    second.message.id = uuid(2901);
    second.message.labelIds = [];
    both.thread.messages.push(second); // archived
    const { offline } = await started(server);
    server.down = true;
    const [first, archived, thread] = [uuid(2001), uuid(2901), uuid(1001)];
    const act = (body: object) => offline.write("POST", "/api/v1/mail/actions", body);
    const labels = async () => Object.fromEntries(((await offline.read(`/api/v1/mail/threads/${thread}`)) as Thread).messages.map((m) => [m.message.id, m.message.labelIds]));

    await act({ action: "trash", messageIds: [first] });
    await act({ action: "untrash", threadIds: [thread] });
    expect(await labels()).toEqual({ [first]: [INBOX], [archived]: [] });

    await act({ action: "trash", threadIds: [thread] });
    await act({ action: "moveTo", threadIds: [thread], labelId: INBOX }); // dropped on the Inbox: out of Trash
    expect(await labels()).toEqual({ [first]: [INBOX], [archived]: [INBOX] });

    await act({ action: "trash", messageIds: [first] });
    await act({ action: "deleteForever", threadIds: [thread] });
    expect(await labels()).toEqual({ [archived]: [INBOX] });
  });

  it("reports a conversation as spam without the person's own answer, as the server (BUG-631)", async () => {
    const server = new FakeServer();
    const both = server.items[0]!;
    const second = structuredClone(both.thread.messages[0]!);
    second.message.id = uuid(2901);
    second.message.labelIds = [SENT];
    both.thread.messages.push(second);
    const { offline } = await started(server);
    server.down = true;
    await offline.write("POST", "/api/v1/mail/actions", { action: "spam", threadIds: [uuid(1001)] });
    const thread = (await offline.read(`/api/v1/mail/threads/${uuid(1001)}`)) as Thread;
    expect(thread.messages.map((m) => m.message.labelIds)).toEqual([[SPAM], [SENT]]);
  });

  it("writes and sends a message offline; it goes out when the connection is back", async () => {
    const { offline, server } = await started();
    server.down = true;
    const draft = (await offline.write("POST", "/api/v1/mail/drafts", { draftId: null, version: null, state: { subject: "Gui sau" } })) as { id: string; version: number };
    expect(draft.id).toMatch(/^offline-/);
    const again = (await offline.write("POST", "/api/v1/mail/drafts", { draftId: draft.id, version: 1, state: { subject: "Gui sau 2" } })) as { id: string; version: number };
    expect(again).toMatchObject({ id: draft.id, version: 2 });
    expect(await offline.write("POST", "/api/v1/mail/drafts", { draftId: "a-server-draft", version: 3, state: {} })).toBeUndefined();
    await offline.write("POST", `/api/v1/mail/drafts/${draft.id}/send`, { archive: false });
    expect(offline.snapshot().pending).toBe(1);

    // The server is in trouble when the send comes: it waits, and the draft the server already has is not saved twice.
    server.down = false;
    server.trouble.add("/api/v1/mail/drafts/server-draft/send");
    await offline.replay();
    expect(offline.snapshot()).toMatchObject({ pending: 1, failedSends: 0 });
    server.trouble.clear();
    server.posts = server.posts.filter((p) => p.path !== "/api/v1/mail/drafts/server-draft/send");
    await offline.replay();
    expect(server.posts.map((p) => p.path)).toEqual(["/api/v1/mail/drafts", "/api/v1/mail/drafts/server-draft/send"]);
    expect((server.posts[0]!.body as { state: { subject: string } }).state.subject).toBe("Gui sau 2");
    expect(offline.snapshot().pending).toBe(0);
  });

  it("sends what waited once when several tabs come back online together (BUG-530)", async () => {
    // The browser's Web Locks: one holder at a time, whichever tab asks.
    let held: Promise<unknown> = Promise.resolve();
    vi.stubGlobal("navigator", { onLine: true, locks: { request: (_: string, run: () => Promise<unknown>) => (held = held.then(run, run)) } });
    const { offline, server, backend } = await started();
    const other = (await started(server, backend)).offline;
    await offline.write("POST", "/api/v1/mail/drafts", { draftId: null, state: { subject: "Mot lan" } });
    const id = (await backend.keys("queue"))[0]!.slice("draft:".length);
    await offline.write("POST", `/api/v1/mail/drafts/${id}/send`, {});
    server.posts = [];
    await Promise.all([offline.start(), other.start(), offline.start()]);
    expect(server.posts.map((p) => p.path)).toEqual(["/api/v1/mail/drafts", "/api/v1/mail/drafts/server-draft/send"]);
    expect(await backend.keys("queue")).toEqual([]);
  });

  it("does not call a message unsent when only the answer to its send was lost (BUG-530)", async () => {
    const { offline, server, backend } = await started();
    await offline.write("POST", "/api/v1/mail/drafts", { draftId: null, state: { subject: "Da gui" } });
    const id = (await backend.keys("queue"))[0]!.slice("draft:".length);
    await offline.write("POST", `/api/v1/mail/drafts/${id}/send`, {});
    const post = server.post.bind(server);
    let sends = 0;
    server.post = <T,>(path: string, body: unknown): Promise<T> => {
      if (!path.endsWith("/send")) return post<T>(path, body);
      return Promise.reject(++sends === 1 ? new TypeError("Failed to fetch") : ({ status: 404, code: "draft_not_found" } satisfies ServerRefusal));
    };
    await offline.replay();
    expect(offline.snapshot()).toMatchObject({ pending: 1, failedSends: 0 });
    await offline.replay();
    expect(offline.snapshot()).toMatchObject({ pending: 0, failedSends: 0, conflicts: 0 });
  });

  it("does not stand in the way of signing out when the browser refuses its storage (BUG-533)", async () => {
    const { offline, backend } = await started();
    backend.wipe = () => Promise.reject(new DOMException("denied", "SecurityError"));
    await offline.wipe();
    expect(offline.usable).toBe(false);
  });

  it("reads a copy of an earlier version anew: other people's mail of a shared mailbox could be in it (BUG-538)", async () => {
    const { server, backend, offline } = await started();
    const put = vi.spyOn(server, "get");
    await new OfflineMail(backend, server, () => Promise.resolve(1e9)).start();
    expect(put.mock.calls.map((c) => c[0]).some((p) => p.includes("/offline/package"))).toBe(false); // this version: only what changed
    (offline as unknown as { version: number }).version = 0; // as an earlier version saved it
    await (offline as unknown as { saveIndex: () => Promise<void> }).saveIndex();
    put.mockClear();
    await new OfflineMail(backend, server, () => Promise.resolve(1e9)).start();
    expect(put.mock.calls.map((c) => c[0]).some((p) => p.includes("/offline/package?days="))).toBe(true);
  });

  it("removes what the server removed and stays within the device limit", async () => {
    const { offline, server } = await started();
    server.modseq = 12;
    server.items = server.items.filter((i) => i.summary.threadId !== uuid(1002));
    server.changes = { changed: [], removed: [uuid(2002)] };
    await offline.sync();
    expect(await offline.read(`/api/v1/mail/threads/${uuid(1002)}`)).toBeUndefined();

    // A device that grants almost nothing: the oldest conversations go until the copy fits.
    const full = (await (await started()).backend.keys("threads")).length;
    const tight = await started(new FakeServer(), new MemoryBackend(), 1);
    expect(full).toBe(2);
    expect(await tight.backend.keys("threads")).toEqual([]);
    expect(tight.offline.snapshot()).toMatchObject({ conversations: 0, usedBytes: 0 });
  });

  it("wipes the copy for another session, when the organisation turns it off, and on wipe()", async () => {
    const backend = new MemoryBackend();
    const { server } = await started(new FakeServer(), backend);
    expect((await backend.keys("threads")).length).toBe(2);

    server.session = "s2";
    const other = new OfflineMail(backend, server, () => Promise.resolve(1e9));
    await other.start();
    expect(await backend.get("meta", "session")).toBe("s2");

    server.allowed = false;
    await other.start();
    expect(other.snapshot().status).toBe("disabled");
    expect(await backend.keys("threads")).toEqual([]);
    expect(await backend.get("meta", "key")).toBeUndefined();

    const third = await started();
    await third.offline.wipe();
    expect(await third.backend.keys("threads")).toEqual([]);
    expect(await third.offline.read("/api/v1/mail/conversations?view=all")).toBeUndefined();
  });

  const writeOffline = async (offline: OfflineMail, server: FakeServer) => {
    server.down = true;
    const d = (await offline.write("POST", "/api/v1/mail/drafts", { draftId: null, version: null, state: { subject: "Gui sau" } })) as { id: string };
    await offline.write("POST", `/api/v1/mail/drafts/${d.id}/send`, { archive: false });
    server.down = false;
  };
  const sent = (server: FakeServer) => server.posts.filter((p) => p.path.endsWith("/send")).length;

  it("sends what was written offline also when the session ran out meanwhile, once (BUG-660)", async () => {
    const backend = new MemoryBackend();
    const { offline, server } = await started(new FakeServer(), backend);
    await writeOffline(offline, server);
    await offline.endSession(); // the server answered 401: the page goes to sign in
    expect(await backend.keys("threads")).toEqual([]);
    expect(await backend.get("meta", "key")).toBeUndefined();
    expect(await new OfflineMail(backend, server).unlock()).toBe(false);
    await new OfflineMail(backend, server).endSession(); // another tab
    server.session = "s2";
    const again = new OfflineMail(backend, server, () => Promise.resolve(1e9));
    await again.start();
    expect(sent(server)).toBe(1);
    expect(again.snapshot().pending).toBe(0);
    await new OfflineMail(backend, server, () => Promise.resolve(1e9)).start();
    expect(sent(server)).toBe(1);
  });

  it("the same when another tab signed in again and this one never heard of the end (BUG-660)", async () => {
    const backend = new MemoryBackend();
    const { offline, server } = await started(new FakeServer(), backend);
    await writeOffline(offline, server);
    server.session = "s2";
    await new OfflineMail(backend, server, () => Promise.resolve(1e9)).start();
    expect(sent(server)).toBe(1);
  });

  it("does not hang when the session is over just as the waiting mail is sent (BUG-660)", async () => {
    let last: Promise<unknown> = Promise.resolve();
    const request = (_: string, run: () => Promise<void>) => { const mine = last.then(run); last = mine.catch(() => undefined); return mine; };
    vi.stubGlobal("navigator", { locks: { request } });
    const backend = new MemoryBackend();
    const { offline, server } = await started(new FakeServer(), backend);
    await writeOffline(offline, server);
    const post = server.post.bind(server);
    server.post = async <T>(): Promise<T> => { await offline.endSession(); throw { status: 401, code: "unauthenticated" }; };
    const done = await Promise.race([offline.replay().then(() => "done"), new Promise((r) => setTimeout(() => r("hangs"), 1500))]);
    expect(done).toBe("done");
    server.post = post;
    server.session = "s2";
    await new OfflineMail(backend, server, () => Promise.resolve(1e9)).start();
    expect(sent(server)).toBe(1);
  });

  it("never sends it as somebody else, and signing out leaves nothing (BUG-660)", async () => {
    const backend = new MemoryBackend();
    const { offline, server } = await started(new FakeServer(), backend);
    await writeOffline(offline, server);
    await offline.endSession();
    server.session = "s2";
    server.docs["/api/v1/me"] = { id: "u2", email: "other@bluemail.test" };
    await new OfflineMail(backend, server, () => Promise.resolve(1e9)).start();
    expect(sent(server)).toBe(0);
    server.docs["/api/v1/me"] = { id: "u1", email: "lan@bluemail.test" };
    server.session = "s3";
    await new OfflineMail(backend, server, () => Promise.resolve(1e9)).start();
    expect(sent(server)).toBe(0);

    const out = await started(new FakeServer());
    await writeOffline(out.offline, out.server);
    await out.offline.endSession();
    await out.offline.wipe();
    expect(await out.backend.keys("meta")).toEqual([]);
  });

  it("opens the copy without a network after a restart", async () => {
    const backend = new MemoryBackend();
    await started(new FakeServer(), backend);
    const server = new FakeServer();
    server.down = true;
    const restarted = new OfflineMail(backend, server);
    expect(await restarted.unlock()).toBe(true);
    expect((await list(restarted, `/api/v1/mail/conversations?labelId=${INBOX}`)).total).toBe(2);
    setDeviceOffline({ enabled: false, days: 7 });
    expect(await new OfflineMail(backend, server).unlock()).toBe(false);
  });
});
