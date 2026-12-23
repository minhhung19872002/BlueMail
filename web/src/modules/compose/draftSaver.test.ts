import { describe, expect, it, vi } from "vitest";
import type { DraftState } from "./composeApi";
import { DraftSaver } from "./draftSaver";

const state = (subject: string) => ({ subject }) as unknown as DraftState;

/** A server whose first answer waits until `answer()`. */
function slowServer() {
  const posts: { id: string | null; version: number | null; subject: string }[] = [];
  let answer = () => {};
  const first = new Promise<void>((r) => (answer = r));
  const saver = new DraftSaver(null, async (id, version, s) => {
    posts.push({ id, version, subject: s.subject });
    const n = posts.length;
    if (n === 1) await first;
    return { id: id ?? "draft-" + n, version: (version ?? 0) + 1 };
  });
  return { posts, saver, answer: () => answer() };
}

describe("DraftSaver (BUG-532)", () => {
  it("saves one draft when Send comes while the first save runs", async () => {
    const { posts, saver, answer } = slowServer();
    saver.dirty = true;
    const auto = saver.save(() => state("a"));
    await vi.waitFor(() => expect(posts).toHaveLength(1));
    saver.dirty = true;
    const waiting = [saver.save(() => state("b")), saver.save(() => state("b"))];
    answer();
    expect(await Promise.all([auto, ...waiting])).toEqual(["draft-1", "draft-1", "draft-1"]);
    expect(posts).toEqual([{ id: null, version: null, subject: "a" }, { id: "draft-1", version: 1, subject: "b" }]);
  });

  it("knows the draft to delete although its first save still runs, and saves nothing after", async () => {
    const { posts, saver, answer } = slowServer();
    saver.dirty = true;
    void saver.save(() => state("a"));
    await vi.waitFor(() => expect(posts).toHaveLength(1));
    saver.dirty = true;
    const later = saver.save(() => state("b"));
    const discarded = saver.discard();
    answer();
    expect(await discarded).toBe("draft-1");
    await later;
    expect(posts).toHaveLength(1);
  });

  it("tries again after a save that failed, and says when closing would lose the last changes", async () => {
    let fail = true;
    const saver = new DraftSaver(null, () => (fail ? Promise.reject(new Error("offline")) : Promise.resolve({ id: "d", version: 1 })));
    expect(await saver.finish(() => state("a"))).toBe(true); // nothing typed
    saver.dirty = true;
    await expect(saver.save(() => state("a"))).rejects.toThrow("offline");
    expect(await saver.finish(() => state("a"))).toBe(false);
    fail = false;
    expect(await saver.finish(() => state("a"))).toBe(true);
    expect(saver.dirty).toBe(false);
  });
});
