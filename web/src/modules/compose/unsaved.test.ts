import { afterEach, describe, expect, it, vi } from "vitest";
import { askBeforeLeaving, forgetUnsaved, watchUnsaved } from "./unsaved";

afterEach(() => forgetUnsaved());

describe("leaving the page with a message being written (BUG-658)", () => {
  it("asks and saves only while something is unsaved", () => {
    let dirty = false;
    const save = vi.fn(async () => true);
    const stop = watchUnsaved("w1", { any: () => dirty, save });
    const leave = () => { const e = new Event("beforeunload", { cancelable: true }); askBeforeLeaving(e as BeforeUnloadEvent); return e.defaultPrevented; };
    expect(leave()).toBe(false);
    expect(save).not.toHaveBeenCalled();
    dirty = true;
    expect(leave()).toBe(true);
    expect(save).toHaveBeenCalledTimes(1);
    stop();
    expect(leave()).toBe(false);
  });
});
