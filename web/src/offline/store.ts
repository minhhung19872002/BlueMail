import type { ConversationPage, ConversationSummary, Labels, MailChanges, MessageBody, Thread } from "../api/types";
import { fold } from "../modules/mail/search";
import type { Backend } from "./backend";
import { importSessionKey, open, openBytes, seal, sealBytes, sealedSize, type Sealed } from "./crypto";

// Offline mail (docs/00 D32, like Outlook on the web / Gmail offline). Per device the person turns it on and picks how many
// days to keep; the copy is encrypted with this sign-in session's key and wiped on sign-out, a revoked session, the
// organisation's policy or another person signing in. While offline the web app reads, searches, writes and acts on the
// copy; the actions wait in a queue and go to the server when the connection is back, where the server's state wins.

export const OfflineDays = [7, 30, 90] as const;
export type OfflineDays = (typeof OfflineDays)[number];

export interface DeviceOffline {
  enabled: boolean;
  days: OfflineDays;
}

const DeviceKey = "bm-offline";

export function deviceOffline(): DeviceOffline {
  try {
    const v = JSON.parse(localStorage.getItem(DeviceKey) ?? "null") as Partial<DeviceOffline> | null;
    return { enabled: v?.enabled === true, days: OfflineDays.includes(v?.days as OfflineDays) ? (v!.days as OfflineDays) : 30 };
  } catch {
    return { enabled: false, days: 30 };
  }
}

export function setDeviceOffline(v: DeviceOffline): void {
  localStorage.setItem(DeviceKey, JSON.stringify(v));
}

/** Most the copy may take on a device: half of what the browser grants, never above this. */
export const MaxBytes = 500 * 1024 * 1024;

export type OfflineStatus = "off" | "disabled" | "syncing" | "ready" | "error";

export interface OfflineState {
  status: OfflineStatus;
  /** The browser cannot reach BlueMail now; reads come from the copy. */
  offline: boolean;
  usedBytes: number;
  limitBytes: number;
  conversations: number;
  pending: number;
  lastSync: string | null;
  /** Queued changes the server refused when they were sent (its state was kept); shown once, then cleared. */
  conflicts: number;
  /** Queued messages the server would not send; they wait in Drafts. */
  failedSends: number;
}

/** The network calls the copy needs, never answered from the copy itself. */
export interface Net {
  get<T>(path: string): Promise<T>;
  post<T>(path: string, body: unknown): Promise<T>;
  delete<T>(path: string): Promise<T>;
}

/** Thrown by the network layer when the server answered with a problem (as opposed to not answering at all). */
export interface ServerRefusal {
  status: number;
  code: string;
}

interface OfflineAccess {
  allowed: boolean;
  key: string | null;
  session: string;
}

interface OfflineThread {
  summary: ConversationSummary;
  thread: Thread;
  bodies: Record<string, MessageBody>;
}

interface OfflinePackage {
  items: OfflineThread[];
  nextCursor: string | null;
  highestModseq: number;
}

interface IndexEntry {
  summary: ConversationSummary;
  messageIds: string[];
  size: number;
  /** Lower-cased text the local search looks in (subject, people, snippet, body text). */
  text: string;
}

interface AttachmentEntry {
  threadId: string;
  name: string;
  type: string;
  size: number;
  at: number;
}

export type QueuedAction = { action: string; threadIds?: string[]; messageIds?: string[]; labelId?: string; fromLabelId?: string; snoozeUntil?: string };

export interface QueuedDraft {
  localId: string;
  version: number;
  state: unknown;
  send: { scheduleAt?: string; archive?: boolean; undoSeconds?: number } | null;
  updatedAt: string;
  /** Set once the server has the draft, so a send tried again does not save a second copy. */
  serverId?: string;
  /** Set before the send is asked for: the answer may be lost although the server took it. */
  asked?: boolean;
}

/** Something written offline whose session ran out before it went: sealed with that session's key, for its writer only (BUG-660). */
interface SetAside {
  owner: string;
  key: CryptoKey;
  name: string;
  sealed: Sealed;
}

type Queued = { seq: string; kind: "action"; request: QueuedAction } | { seq: string; kind: "draft"; draft: QueuedDraft };

const isRefusal = (e: unknown): e is ServerRefusal => typeof e === "object" && e !== null && typeof (e as ServerRefusal).status === "number" && (e as ServerRefusal).status > 0;
/** The server said no to this change (4xx): its state wins. A 5xx or 429 is the server's trouble, tried again later. */
const isFinalRefusal = (e: unknown): boolean => isRefusal(e) && e.status < 500 && e.status !== 429;

const PageSize = 50;
/** 2: an earlier copy may hold mail of a shared mailbox (BUG-538) and is read anew. */
const CopyVersion = 2;

export class OfflineMail {
  private key: CryptoKey | null = null;
  private index = new Map<string, IndexEntry>();
  private attachments = new Map<string, AttachmentEntry>();
  private docs = new Map<string, unknown>();
  private modseq = 0;
  private version = CopyVersion;
  private days: OfflineDays = 30;
  private seq = 0;
  private syncing: Promise<void> | null = null;
  private listeners = new Set<() => void>();
  private state: OfflineState = {
    status: "off", offline: false, usedBytes: 0, limitBytes: MaxBytes, conversations: 0, pending: 0, lastSync: null, conflicts: 0, failedSends: 0,
  };

  constructor(
    private readonly backend: Backend,
    private readonly net: Net,
    private readonly limit: () => Promise<number> = defaultLimit,
  ) {}

  // ---------- state for the UI ----------

  snapshot = (): OfflineState => this.state;

  subscribe = (fn: () => void): (() => void) => {
    this.listeners.add(fn);
    return () => this.listeners.delete(fn);
  };

  private set(patch: Partial<OfflineState>) {
    this.state = { ...this.state, ...patch };
    for (const l of this.listeners) l();
  }

  /** The copy can answer reads (it is unlocked and holds something). */
  get usable(): boolean {
    return this.key !== null && deviceOffline().enabled;
  }

  setOffline(offline: boolean) {
    if (this.state.offline !== offline) this.set({ offline });
  }

  clearNotices() {
    this.set({ conflicts: 0, failedSends: 0 });
  }

  // ---------- lifecycle ----------

  /** Opens the copy kept on this device (no network): offline start-up. */
  async unlock(): Promise<boolean> {
    if (!deviceOffline().enabled) return false;
    const key = await this.backend.get<CryptoKey>("meta", "key");
    if (!key) return false;
    this.key = key;
    try {
      await this.loadIndex();
    } catch {
      await this.wipe();
      return false;
    }
    this.set({ status: "ready" });
    return true;
  }

  /** Online: asks whether offline mail is allowed and this session's key, wipes a copy that is not this session's, then syncs. */
  async start(): Promise<void> {
    const device = deviceOffline();
    if (!device.enabled) {
      await this.wipe();
      this.set({ status: "off" });
      return;
    }
    let access: OfflineAccess;
    try {
      access = await this.net.get<OfflineAccess>("/api/v1/me/offline");
    } catch (e) {
      if (isRefusal(e)) this.set({ status: "error" });
      return; // not reachable: keep what is on the device
    }
    if (!access.allowed || !access.key) {
      await this.wipe();
      this.set({ status: "disabled" });
      return;
    }
    const session = await this.backend.get<string>("meta", "session");
    if (session !== access.session) await this.endSession();
    if (!this.key || session !== access.session) {
      this.key = await importSessionKey(access.key);
      await this.backend.put("meta", "key", this.key);
      await this.backend.put("meta", "session", access.session);
      await this.loadIndex();
    }
    await this.takeBack();
    await this.replay();
    await this.sync();
  }

  /**
   * The session ran out or was revoked: the copy of the mailbox goes (D32). What the person wrote offline exists nowhere else: it was
   * deleted with the copy without a word; it is set aside, still sealed, until the same person signs in here (BUG-660).
   */
  endSession(): Promise<void> {
    const run = async () => {
      let kept: SetAside[] = [];
      try {
        kept = (await this.backend.get<SetAside[]>("meta", "aside")) ?? [];
        const key = await this.backend.get<CryptoKey>("meta", "key");
        const me = await this.backend.get<Sealed>("meta", "doc:/api/v1/me");
        const owner = key && me ? (await open<{ id?: string }>(key, me)).id : undefined;
        if (key && owner) {
          for (const name of await this.backend.keys("queue")) {
            const sealed = await this.backend.get<Sealed>("queue", name);
            if (sealed) kept.push({ owner, key, name, sealed });
          }
        }
      } catch {
        // storage refused or unreadable: nothing can be kept
      }
      await this.wipe();
      if (kept.length > 0) await this.backend.put("meta", "aside", kept).catch(() => undefined);
    };
    // The answer that ends the session may be to the very mail being sent: that turn is this one's own.
    return this.sending ? run() : alone(run);
  }

  /** What this person wrote in an earlier session goes back into the queue; somebody else's is deleted. */
  private async takeBack(): Promise<void> {
    if (!(await this.backend.get("meta", "aside"))) return;
    const me = await this.net.get<{ id: string }>("/api/v1/me").catch(() => null);
    if (!me) return; // not reachable: at the next start
    await alone(async () => {
      const kept = (await this.backend.get<SetAside[]>("meta", "aside")) ?? [];
      for (const x of kept) {
        if (x.owner !== me.id) continue;
        const item = await open<Queued>(x.key, x.sealed).catch(() => null);
        if (item) await this.backend.put("queue", x.name, await seal(this.key!, item));
      }
      await this.backend.delete("meta", "aside");
    });
  }

  /** Sign-out, a revoked session, the policy turned off, or turned off on this device: nothing of the copy stays. */
  async wipe(): Promise<void> {
    this.key = null;
    this.index.clear();
    this.attachments.clear();
    this.docs.clear();
    this.modseq = 0;
    // A browser that refuses its storage has no copy to remove; signing out goes on (BUG-533: it stopped here, still signed in).
    await this.backend.wipe().catch(() => undefined);
    this.set({ usedBytes: 0, conversations: 0, pending: 0, lastSync: null, status: deviceOffline().enabled ? "syncing" : "off" });
  }

  private async loadIndex() {
    const key = this.key!;
    this.index.clear();
    this.attachments.clear();
    this.docs.clear();
    const sealedIndex = await this.backend.get<Sealed>("meta", "index");
    const meta = sealedIndex ? await open<{ entries: [string, IndexEntry][]; attachments: [string, AttachmentEntry][]; modseq: number; days: OfflineDays; lastSync: string | null; version?: number }>(key, sealedIndex) : null;
    for (const [id, e] of meta?.entries ?? []) this.index.set(id, e);
    for (const [id, a] of meta?.attachments ?? []) this.attachments.set(id, a);
    this.modseq = meta?.version === CopyVersion ? meta.modseq : 0;
    this.days = meta?.days ?? deviceOffline().days;
    for (const name of await this.backend.keys("meta")) {
      if (!name.startsWith("doc:")) continue;
      const sealed = await this.backend.get<Sealed>("meta", name);
      if (sealed) this.docs.set(name.slice(4), await open(key, sealed));
    }
    const queue = await this.backend.keys("queue");
    this.seq = queue.length;
    this.set({ conversations: this.index.size, pending: queue.length, lastSync: meta?.lastSync ?? null, usedBytes: this.used() });
  }

  private async saveIndex() {
    if (!this.key) return;
    const value = { entries: [...this.index], attachments: [...this.attachments], modseq: this.modseq, days: this.days, lastSync: this.state.lastSync, version: this.version };
    await this.backend.put("meta", "index", await seal(this.key, value));
    this.set({ conversations: this.index.size, usedBytes: this.used() });
  }

  private used(): number {
    let n = 0;
    for (const e of this.index.values()) n += e.size;
    for (const a of this.attachments.values()) n += a.size;
    return n;
  }

  // ---------- documents the app shell needs offline (profile, settings, labels) ----------

  /** Keeps the latest answer of a GET the shell needs when it starts offline. */
  async remember(path: string, value: unknown): Promise<void> {
    if (!this.key || !DocPaths.has(path)) return;
    this.docs.set(path, value);
    await this.backend.put("meta", "doc:" + path, await seal(this.key, value));
  }

  // ---------- sync ----------

  sync(): Promise<void> {
    this.syncing ??= this.runSync().finally(() => (this.syncing = null));
    return this.syncing;
  }

  private async runSync() {
    if (!this.key) return;
    const device = deviceOffline();
    this.set({ status: "syncing", limitBytes: Math.min(MaxBytes, await this.limit()) });
    try {
      if (this.modseq === 0 || device.days !== this.days) {
        await this.fullSync(device.days);
      } else {
        const changes = await this.net.get<MailChanges>(`/api/v1/mail/changes?sinceModseq=${this.modseq}`);
        if (changes.tooOld) await this.fullSync(device.days);
        else await this.applyChanges(changes);
      }
      // What every page asks for first (who, settings, folders): kept even when the app had them already in memory.
      for (const path of DocPaths) await this.remember(path, await this.net.get(path));
      await this.enforceLimit();
      this.set({ status: "ready", lastSync: new Date().toISOString() });
      await this.saveIndex();
    } catch (e) {
      this.set({ status: isRefusal(e) ? "error" : "ready" });
    }
  }

  private async fullSync(days: OfflineDays) {
    const seen = new Set<string>();
    let cursor: string | null = null;
    let highest = 0;
    do {
      const page: OfflinePackage = await this.net.get<OfflinePackage>(`/api/v1/mail/offline/package?days=${days}` + (cursor ? `&cursor=${encodeURIComponent(cursor)}` : ""));
      if (highest === 0) highest = page.highestModseq;
      for (const item of page.items) {
        seen.add(item.summary.threadId);
        await this.store(item);
      }
      cursor = page.nextCursor;
      await this.saveIndex();
    } while (cursor);
    for (const id of [...this.index.keys()]) if (!seen.has(id)) await this.drop(id);
    this.modseq = highest;
    this.days = days;
  }

  private async applyChanges(changes: MailChanges) {
    const threads = new Set<string>();
    for (const c of changes.changed) threads.add(c.threadId);
    const owner = new Map<string, string>();
    for (const [id, e] of this.index) for (const m of e.messageIds) owner.set(m, id);
    for (const r of changes.removed) {
      const t = owner.get(r);
      if (t) threads.add(t);
    }
    const ids = [...threads];
    const cutoff = Date.now() - this.days * 86_400_000;
    for (let i = 0; i < ids.length; i += 25) {
      const batch = ids.slice(i, i + 25);
      const page = await this.net.get<OfflinePackage>(`/api/v1/mail/offline/package?days=${this.days}&` + batch.map((t) => "threadIds=" + t).join("&"));
      const back = new Set(page.items.map((x) => x.summary.threadId));
      for (const item of page.items) {
        if (Date.parse(item.summary.lastMessageAt) >= cutoff || this.index.has(item.summary.threadId)) await this.store(item);
      }
      for (const t of batch) if (!back.has(t)) await this.drop(t);
    }
    this.modseq = changes.highestModseq;
  }

  private async store(item: OfflineThread) {
    const sealed = await seal(this.key!, item);
    await this.backend.put("threads", item.summary.threadId, sealed);
    const people = item.summary.participants.map((p) => `${p.name ?? ""} ${p.address}`).join(" ");
    const bodies = Object.values(item.bodies).map((b) => b.text ?? stripHtml(b.htmlDocument ?? "")).join(" ");
    this.index.set(item.summary.threadId, {
      summary: item.summary,
      messageIds: item.thread.messages.map((m) => m.message.id),
      size: sealedSize(sealed),
      text: `${item.summary.subject ?? ""} ${people} ${item.summary.snippet ?? ""} ${bodies}`.toLowerCase(),
    });
  }

  private async drop(threadId: string) {
    this.index.delete(threadId);
    await this.backend.delete("threads", threadId);
    for (const [id, a] of [...this.attachments]) {
      if (a.threadId !== threadId) continue;
      this.attachments.delete(id);
      await this.backend.delete("attachments", id);
    }
  }

  /** Over the device limit: opened attachments go first (oldest first), then the oldest conversations. */
  private async enforceLimit() {
    const limit = this.state.limitBytes;
    const files = [...this.attachments].sort((a, b) => a[1].at - b[1].at);
    while (this.used() > limit && files.length > 0) {
      const [id] = files.shift()!;
      this.attachments.delete(id);
      await this.backend.delete("attachments", id);
    }
    const byAge = [...this.index].sort((a, b) => Date.parse(a[1].summary.lastMessageAt) - Date.parse(b[1].summary.lastMessageAt));
    while (this.used() > limit && byAge.length > 0) await this.drop(byAge.shift()![0]);
  }

  // ---------- attachments opened while online ----------

  async rememberAttachment(id: string, threadId: string, name: string, blob: Blob): Promise<void> {
    if (!this.key || !this.index.has(threadId)) return;
    const sealed = await sealBytes(this.key, await blob.arrayBuffer());
    await this.backend.put("attachments", id, sealed);
    this.attachments.set(id, { threadId, name, type: blob.type, size: sealedSize(sealed), at: Date.now() });
    await this.enforceLimit();
    await this.saveIndex();
  }

  hasAttachment(id: string): boolean {
    return this.attachments.has(id);
  }

  async attachment(id: string): Promise<Blob | null> {
    const meta = this.attachments.get(id);
    const sealed = meta && this.key ? await this.backend.get<Sealed>("attachments", id) : undefined;
    if (!meta || !sealed) return null;
    return new Blob([await openBytes(this.key!, sealed)], { type: meta.type });
  }

  // ---------- reads while offline ----------

  /** The answer of a GET from the copy; undefined when the copy does not hold it. */
  async read(path: string): Promise<unknown> {
    if (!this.key) return undefined;
    const url = new URL(path, "http://x");
    if (url.searchParams.has("mailboxId")) return undefined; // only the person's own mailbox is kept
    const p = url.pathname;
    if (DocPaths.has(p)) return this.docs.get(p);
    if (p === "/api/v1/mail/conversations") return this.list(url.searchParams);
    let m = /^\/api\/v1\/mail\/threads\/([0-9a-f-]{36})$/.exec(p);
    if (m) return (await this.thread(m[1]!))?.thread;
    m = /^\/api\/v1\/mail\/messages\/([0-9a-f-]{36})\/body$/.exec(p);
    if (m) {
      const owner = [...this.index].find(([, e]) => e.messageIds.includes(m![1]!));
      return owner ? (await this.thread(owner[0]))?.bodies[m[1]!] : undefined;
    }
    m = /^\/api\/v1\/mail\/drafts\/(offline-[0-9a-z-]+)$/.exec(p);
    if (m) {
      const d = await this.draft(m[1]!);
      return d ? { id: d.localId, version: d.version, state: d.state, messageId: null, updatedAt: d.updatedAt } : undefined;
    }
    return undefined;
  }

  private async thread(id: string): Promise<OfflineThread | null> {
    const sealed = await this.backend.get<Sealed>("threads", id);
    return sealed ? open<OfflineThread>(this.key!, sealed) : null;
  }

  private list(q: URLSearchParams): ConversationPage {
    const labelId = q.get("labelId");
    const terms = (q.get("q") ?? "").toLowerCase().split(/\s+/).filter(Boolean);
    const offset = Number(q.get("cursor") ?? "0") || 0;
    const limit = Math.min(Number(q.get("limit") ?? PageSize) || PageSize, 200);
    const hidden = this.systemIds(["TRASH", "SPAM"]);
    const items = [...this.index.values()]
      .filter((e) => (labelId ? e.summary.labelIds.includes(labelId) : !e.summary.labelIds.some((l) => hidden.includes(l))))
      .filter((e) => terms.every((t) => matches(e, t, (k) => this.systemIds([k])[0])))
      .map((e) => e.summary)
      .sort((a, b) => Number(b.pinned) - Number(a.pinned) || Date.parse(b.lastMessageAt) - Date.parse(a.lastMessageAt));
    const page = items.slice(offset, offset + limit);
    return { items: page, nextCursor: offset + limit < items.length ? String(offset + limit) : null, total: items.length, totalExact: true, sort: "date" };
  }

  private systemIds(keys: string[]): string[] {
    const labels = this.docs.get("/api/v1/mail/labels") as Labels | undefined;
    return (labels?.labels ?? []).filter((l) => l.systemKey && keys.includes(l.systemKey)).map((l) => l.id);
  }

  // ---------- writes while offline ----------

  /** A write made offline: applied to the copy at once, sent when the connection is back. Undefined when it cannot wait. */
  async write(method: string, path: string, body: unknown): Promise<unknown> {
    if (!this.key || path.includes("mailboxId=")) return undefined;
    const p = new URL(path, "http://x").pathname;
    if (method === "POST" && p === "/api/v1/mail/actions") {
      const request = body as QueuedAction;
      await this.enqueue({ seq: this.nextSeq(), kind: "action", request });
      const touched = await this.applyLocally(request);
      return { messages: touched, modseq: 0 };
    }
    if (method === "POST" && p === "/api/v1/mail/drafts") {
      const b = body as { draftId: string | null; state: unknown };
      const old = b.draftId?.startsWith("offline-") ? await this.draft(b.draftId) : null;
      if (b.draftId && !old) return undefined; // a server draft cannot be changed offline
      const draft: QueuedDraft = { localId: old?.localId ?? "offline-" + crypto.randomUUID(), version: (old?.version ?? 0) + 1, state: b.state, send: null, updatedAt: new Date().toISOString() };
      await this.putDraft(draft);
      return { id: draft.localId, version: draft.version, state: draft.state, messageId: null, updatedAt: draft.updatedAt };
    }
    let m = /^\/api\/v1\/mail\/drafts\/(offline-[0-9a-z-]+)\/send$/.exec(p);
    if (method === "POST" && m) {
      const draft = await this.draft(m[1]!);
      if (!draft) return undefined;
      draft.send = (body ?? {}) as QueuedDraft["send"];
      await this.putDraft(draft);
      return { outgoingId: draft.localId, draftId: draft.localId, sendAt: new Date().toISOString(), scheduled: false };
    }
    m = /^\/api\/v1\/mail\/outgoing\/(offline-[0-9a-z-]+)\/cancel$/.exec(p);
    if (method === "POST" && m) {
      const draft = await this.draft(m[1]!);
      if (!draft) return undefined;
      draft.send = null;
      await this.putDraft(draft);
      return draft.localId;
    }
    m = /^\/api\/v1\/mail\/drafts\/(offline-[0-9a-z-]+)$/.exec(p);
    if (method === "DELETE" && m) {
      await this.backend.delete("queue", "draft:" + m[1]!);
      this.set({ pending: (await this.backend.keys("queue")).length });
      return true;
    }
    return undefined;
  }

  private nextSeq() {
    return String(Date.now()).padStart(15, "0") + "-" + String(++this.seq).padStart(6, "0");
  }

  private async enqueue(item: Queued) {
    const key = item.kind === "draft" ? "draft:" + item.draft.localId : "action:" + item.seq;
    await this.backend.put("queue", key, await seal(this.key!, item));
    this.set({ pending: (await this.backend.keys("queue")).length });
  }

  private async draft(localId: string): Promise<QueuedDraft | null> {
    const sealed = await this.backend.get<Sealed>("queue", "draft:" + localId);
    return sealed ? (await open<Queued & { kind: "draft" }>(this.key!, sealed)).draft : null;
  }

  private async putDraft(draft: QueuedDraft) {
    const existing = await this.backend.get<Sealed>("queue", "draft:" + draft.localId);
    const seq = existing ? (await open<Queued>(this.key!, existing)).seq : this.nextSeq();
    await this.enqueue({ seq, kind: "draft", draft });
  }

  /** Drafts written offline that have not been sent (shown in Drafts while offline). */
  async pendingDrafts(): Promise<QueuedDraft[]> {
    if (!this.key) return [];
    const out: QueuedDraft[] = [];
    for (const k of await this.backend.keys("queue")) {
      if (!k.startsWith("draft:")) continue;
      const d = await this.draft(k.slice(6));
      if (d) out.push(d);
    }
    return out;
  }

  /**
   * The draft on the server that a draft written offline became. A window still open on it went on saving under the name it had here,
   * which the server does not know. Null while it waits in the queue; id null when it is in neither place (then it is a new draft).
   */
  async serverDraft(localId: string): Promise<{ id: string | null; version: number | null } | null> {
    if (navigator.onLine) await this.replay();
    const known = await this.backend.get<{ id: string; version: number }>("meta", "draft:" + localId);
    if (known) return known;
    return (await this.backend.get("queue", "draft:" + localId)) ? null : { id: null, version: null };
  }

  private async applyLocally(r: QueuedAction): Promise<number> {
    const [inbox, trash, spam, starred, snoozed] = ["INBOX", "TRASH", "SPAM", "STARRED", "SNOOZED"].map((k) => this.systemIds([k])[0]);
    const written = this.systemIds(["SENT", "DRAFTS", "SCHEDULED", "TRASH"]);
    const targets = new Map<string, Set<string> | null>(); // thread -> messages (null = all)
    for (const t of r.threadIds ?? []) targets.set(t, null);
    for (const m of r.messageIds ?? []) {
      const owner = [...this.index].find(([, e]) => e.messageIds.includes(m));
      if (!owner) continue;
      const set = targets.get(owner[0]);
      if (set !== null) targets.set(owner[0], (set ?? new Set()).add(m));
    }
    let touched = 0;
    for (const [threadId, only] of targets) {
      const item = await this.thread(threadId);
      if (!item) continue;
      // The messages meant, as the server decides (MailActionHandler.TargetsAsync, BUG-620).
      const inBin = (ids: string[]) => ids.some((l) => l === trash || l === spam);
      const all = item.thread.messages.map((x) => x.message);
      const from = r.action === "moveTo" && r.fromLabelId !== undefined && inBin([r.fromLabelId]);
      const mixed = r.action === "moveTo" && all.some((x) => inBin(x.labelIds)) && !all.every((x) => inBin(x.labelIds));
      const meant = (msg: { id: string; labelIds: string[] }) => {
        if (only) return only.has(msg.id);
        if (r.action === "deleteForever") return inBin(msg.labelIds);
        if (r.action === "untrash") return !!trash && msg.labelIds.includes(trash);
        if (r.action === "notSpam") return !!spam && msg.labelIds.includes(spam);
        if (r.action === "spam" || r.action === "reportPhishing") return (!!inbox && msg.labelIds.includes(inbox)) || !msg.labelIds.some((l) => written.includes(l)); // BUG-631
        return !mixed || inBin(msg.labelIds) === from;
      };
      if (r.action === "deleteForever") {
        const left = item.thread.messages.filter((x) => !meant(x.message));
        touched += item.thread.messages.length - left.length;
        if (left.length === 0) {
          await this.drop(threadId);
          continue;
        }
        item.thread.messages = left;
      }
      for (const tm of item.thread.messages) {
        const msg = tm.message;
        if (r.action === "deleteForever" || !meant(msg)) continue;
        touched++;
        const labels = new Set(msg.labelIds);
        const swap = (add: string | undefined, remove: (string | undefined)[]) => {
          for (const x of remove) if (x) labels.delete(x);
          if (add) labels.add(add);
        };
        switch (r.action) {
          case "markRead": msg.seen = true; break;
          case "markUnread": msg.seen = false; break;
          case "star": msg.starred = true; swap(starred, []); break;
          case "unstar": msg.starred = false; swap(undefined, [starred]); break;
          case "important": msg.important = true; break;
          case "notImportant": msg.important = false; break;
          case "archive": swap(undefined, [inbox]); break;
          case "moveToInbox": swap(inbox, [trash, spam]); break;
          case "trash": swap(trash, [inbox, spam, snoozed]); break;
          case "untrash": swap(inbox, [trash]); break;
          case "spam": case "reportPhishing": swap(spam, [inbox, trash, snoozed]); break;
          case "notSpam": swap(inbox, [spam]); break;
          case "addLabel": swap(r.labelId, []); break;
          case "removeLabel": swap(undefined, [r.labelId]); break;
          case "moveTo": swap(r.labelId, r.fromLabelId ? [r.fromLabelId] : [inbox, trash, spam]); break;
          default: break;
        }
        msg.labelIds = [...labels];
      }
      const msgs = item.thread.messages.map((x) => x.message);
      item.summary = {
        ...item.summary,
        unreadCount: msgs.filter((x) => !x.seen).length,
        starred: msgs.some((x) => x.starred),
        important: msgs.some((x) => x.important),
        labelIds: [...new Set(msgs.flatMap((x) => x.labelIds))],
        pinned: r.action === "pin" ? true : r.action === "unpin" ? false : item.summary.pinned,
      };
      if (r.action === "pin" || r.action === "unpin") item.thread.pinned = item.summary.pinned;
      await this.store(item);
    }
    await this.saveIndex();
    return touched;
  }

  // ---------- back online ----------

  private replaying: Promise<void> | null = null;
  private sending = false;

  /**
   * Sends what waited, oldest first. The server's state wins: refused changes are dropped and counted for the person. One tab at a
   * time: all of them hear that the network is back, and each sent the same messages (BUG-530).
   */
  replay(): Promise<void> {
    this.replaying ??= alone(async () => {
      this.sending = true;
      await this.runReplay().finally(() => { this.sending = false; });
    }).finally(() => (this.replaying = null));
    return this.replaying;
  }

  private async runReplay(): Promise<void> {
    if (!this.key) return;
    const keys = await this.backend.keys("queue");
    const items: [string, Queued][] = [];
    for (const k of keys) {
      const sealed = await this.backend.get<Sealed>("queue", k);
      if (sealed) items.push([k, await open<Queued>(this.key, sealed)]);
    }
    items.sort((a, b) => a[1].seq.localeCompare(b[1].seq));
    let conflicts = 0;
    let failedSends = 0;
    for (const [k, item] of items) {
      try {
        if (item.kind === "action") {
          await this.net.post("/api/v1/mail/actions", item.request);
        } else {
          if (!item.draft.serverId) {
            const saved = await this.net.post<{ id: string; version: number }>("/api/v1/mail/drafts", { draftId: null, version: null, state: item.draft.state });
            item.draft.serverId = saved.id;
            await this.backend.put("meta", "draft:" + item.draft.localId, { id: saved.id, version: saved.version });
            await this.backend.put("queue", k, await seal(this.key, item));
          }
          if (item.draft.send) {
            const askedBefore = item.draft.asked === true;
            item.draft.asked = true;
            await this.backend.put("queue", k, await seal(this.key, item));
            try {
              await this.net.post(`/api/v1/mail/drafts/${item.draft.serverId}/send`, { ...item.draft.send, undoSeconds: 0 });
            } catch (e) {
              if (!isFinalRefusal(e)) throw e;
              const code = (e as ServerRefusal).code;
              // Asked for earlier and the draft is gone or on its way: it was sent, only the answer was lost.
              if (!(askedBefore && (code === "draft_not_found" || code === "already_sending"))) failedSends++; // kept as a server draft
            }
          }
        }
      } catch (e) {
        if (!isFinalRefusal(e)) break; // the connection went again or the server is in trouble: the rest waits
        conflicts++;
      }
      await this.backend.delete("queue", k);
    }
    this.set({
      pending: (await this.backend.keys("queue")).length,
      conflicts: this.state.conflicts + conflicts,
      failedSends: this.state.failedSends + failedSends,
    });
  }
}

/** One tab at a time does what touches the queue. */
async function alone(run: () => Promise<void>): Promise<void> {
  const locks = (typeof navigator === "undefined" ? undefined : navigator.locks) as LockManager | undefined;
  await (locks ? locks.request("bluemail-offline-replay", run) : run());
}

/** GETs the shell needs to start and show the mailbox offline. */
const DocPaths = new Set(["/api/v1/me", "/api/v1/me/settings", "/api/v1/mail/labels"]);

/** The server's search operators the copy understands (SearchQuery); any other term is looked for in the text. */
function matches(e: IndexEntry, term: string, systemLabel: (key: string) => string | undefined): boolean {
  const s = e.summary;
  const box = /^(category|in):(.+)$/.exec(term);
  if (box) {
    const key = box[1] === "category" ? `CATEGORY_${box[2]!.toUpperCase()}` : box[2]!.toUpperCase();
    const id = systemLabel(key);
    // Primary is mail in no other category, as on the server (SearchQuery "category").
    if (key === "CATEGORY_PRIMARY") {
      const others = ["SOCIAL", "PROMOTIONS", "UPDATES", "FORUMS"].map((c) => systemLabel(`CATEGORY_${c}`)).filter((x): x is string => !!x);
      return !others.some((o) => s.labelIds.includes(o));
    }
    if (id) return s.labelIds.includes(id);
  }
  if (term === "is:unread") return s.unreadCount > 0;
  if (term === "is:read") return s.unreadCount === 0;
  if (term === "is:starred") return s.starred;
  if (term === "has:attachment") return s.hasAttachments;
  const from = /^from:(.+)$/.exec(term);
  if (from) return s.participants.some((p) => fold(`${p.name ?? ""} ${p.address}`).includes(fold(from[1]!)));
  const subject = /^subject:(.+)$/.exec(term);
  if (subject) return fold(s.subject ?? "").includes(fold(subject[1]!));
  return fold(e.text).includes(fold(term.replace(/^"|"$/g, ""))); // accents aside, as on the server (BUG-751)
}

function stripHtml(html: string): string {
  return html.replace(/<style[\s\S]*?<\/style>|<script[\s\S]*?<\/script>/gi, " ").replace(/<[^>]+>/g, " ").replace(/&nbsp;/g, " ").replace(/\s+/g, " ");
}

async function defaultLimit(): Promise<number> {
  const quota = typeof navigator !== "undefined" && navigator.storage?.estimate ? (await navigator.storage.estimate()).quota : undefined;
  return quota ? Math.floor(quota / 2) : MaxBytes;
}
