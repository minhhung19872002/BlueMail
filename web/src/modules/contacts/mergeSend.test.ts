import { describe, expect, it, vi } from "vitest";
import { ApiError } from "../../api/client";
import { emptyDraft } from "../compose/composeApi";
import { mergeSend, type MergeTarget } from "./mergeSend";

const people = ["a", "b", "c"].map((n) => ({ displayName: n, email: `${n}@x.test` }));
const write = (c: MergeTarget) => ({ ...emptyDraft(), subject: c.email });

function server(answer: (email: string) => Error | null) {
  const got: string[] = [];
  return {
    got,
    save: (_: null, __: null, s: { subject: string }) => Promise.resolve({ id: s.subject }),
    send: vi.fn((id: string) => {
      const e = answer(id);
      if (e) return Promise.reject(e);
      got.push(id);
      return Promise.resolve();
    }),
    discard: vi.fn(() => Promise.resolve()),
  };
}

describe("mergeSend (BUG-542)", () => {
  it("goes on after a refused address and tries again only with those left", async () => {
    let bad = true;
    const s = server((e) => (bad && e === "b@x.test" ? new ApiError(400, "invalid_recipient", "") : null));
    const sent = vi.fn();
    const first = await mergeSend(people, write, s, sent);
    expect(s.got).toEqual(["a@x.test", "c@x.test"]);
    expect(first.left.map((c) => c.email)).toEqual(["b@x.test"]);
    expect(s.discard).toHaveBeenCalledWith("b@x.test");
    expect(sent).toHaveBeenCalledTimes(2);
    bad = false;
    expect((await mergeSend(first.left, write, s, sent)).left).toEqual([]);
    expect(s.got).toEqual(["a@x.test", "c@x.test", "b@x.test"]);
  });

  it("stops at the daily limit and keeps the rest", async () => {
    const s = server((e) => (e === "a@x.test" ? null : new ApiError(429, "daily_send_limit", "")));
    expect((await mergeSend(people, write, s, () => {})).left.map((c) => c.email)).toEqual(["b@x.test", "c@x.test"]);
    expect(s.send).toHaveBeenCalledTimes(2);
  });

  it("does not write a message anew when only the answer to its send was lost", async () => {
    let lost = true;
    const s = server((e) => (e !== "b@x.test" ? null : lost ? new TypeError("Failed to fetch") : new ApiError(404, "draft_not_found", "")));
    const first = await mergeSend(people, write, s, () => {});
    expect(first.left.map((c) => [c.email, c.draftId])).toEqual([["b@x.test", "b@x.test"], ["c@x.test", undefined]]);
    lost = false;
    const save = vi.spyOn(s, "save");
    expect((await mergeSend(first.left, write, s, () => {})).left).toEqual([]);
    expect(save).toHaveBeenCalledTimes(1); // only c
    expect(s.got).toEqual(["a@x.test", "c@x.test"]);
  });
});
