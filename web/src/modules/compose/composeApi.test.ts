import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import { setDeviceOffline, type Net, type OfflineMail } from "../../offline/store";
import { composeApi, emptyDraft } from "./composeApi";

const server = vi.hoisted(() => ({ down: false, saved: [] as unknown[] }));
vi.mock("../../offline/instance", async () => {
  const { MemoryBackend: Backend } = await import("../../offline/backend");
  const { OfflineMail: Mail } = await import("../../offline/store");
  const net = {
    get: async (path: string) => {
      if (server.down) throw new TypeError("Failed to fetch");
      if (path === "/api/v1/me/offline") return { allowed: true, key: btoa("k".repeat(32)), session: "s1" };
      return path.includes("package") ? { items: [], nextCursor: null, highestModseq: 1 } : path.includes("changes") ? { highestModseq: 1, tooOld: false, changed: [], removed: [] } : {};
    },
    post: async (path: string, body: unknown) => {
      if (server.down) throw new TypeError("Failed to fetch");
      if (path === "/api/v1/mail/drafts") server.saved.push(body);
      return { id: "server-1", version: 1 };
    },
    delete: async () => true,
  } as unknown as Net;
  return { offlineMail: new Mail(new Backend(), net, () => Promise.resolve(1e9)) };
});

afterEach(() => vi.restoreAllMocks());

describe("a compose window that stays open when the connection comes back", () => {
  it("goes on with the draft the server got, not with its name on this device", async () => {
    const { offlineMail } = await import("../../offline/instance") as unknown as { offlineMail: OfflineMail };
    setDeviceOffline({ enabled: true, days: 7 });
    await offlineMail.start();
    server.down = true;
    const text = (subject: string) => ({ ...emptyDraft(), subject });
    const first = (await offlineMail.write("POST", "/api/v1/mail/drafts", { draftId: null, version: null, state: text("a") })) as { id: string; version: number };
    expect(first.id).toMatch(/^offline-/);

    server.down = false; // nobody has sent the queue yet: the window's own save comes first
    const post = vi.spyOn(api, "post").mockResolvedValue({ id: "server-1", version: 2 });
    const del = vi.spyOn(api, "delete").mockResolvedValue(true);
    await composeApi.save(first.id, first.version, text("ab"));
    expect(server.saved).toHaveLength(1);
    expect(post).toHaveBeenLastCalledWith("/api/v1/mail/drafts", { draftId: "server-1", version: 1, state: text("ab") });
    await composeApi.send(first.id, { undoSeconds: 5 });
    expect(post).toHaveBeenLastCalledWith("/api/v1/mail/drafts/server-1/send", { undoSeconds: 5 });
    await composeApi.discard(first.id);
    expect(del).toHaveBeenLastCalledWith("/api/v1/mail/drafts/server-1");

    // Known neither here nor there (the server refused it): the text is a new draft, not lost.
    await composeApi.save("offline-gone", 3, text("abc"));
    expect(post).toHaveBeenLastCalledWith("/api/v1/mail/drafts", { draftId: null, version: null, state: text("abc") });
  });

  it("keeps the draft on this device while the server is away", async () => {
    const { offlineMail } = await import("../../offline/instance") as unknown as { offlineMail: OfflineMail };
    server.down = true;
    const d = (await offlineMail.write("POST", "/api/v1/mail/drafts", { draftId: null, version: null, state: emptyDraft() })) as { id: string; version: number };
    const post = vi.spyOn(api, "post").mockResolvedValue({ id: d.id, version: 2 });
    await composeApi.save(d.id, d.version, emptyDraft());
    expect(post).toHaveBeenLastCalledWith("/api/v1/mail/drafts", { draftId: d.id, version: 1, state: emptyDraft() });
  });
});
