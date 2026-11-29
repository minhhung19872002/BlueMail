import { afterEach, describe, expect, it, vi } from "vitest";
import { chime } from "./realtime";

describe("new mail chime", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("is silent without Web Audio", () => {
    vi.stubGlobal("AudioContext", undefined);
    expect(() => chime()).not.toThrow();
  });

  it("plays two short notes", () => {
    const started: number[] = [];
    const node = () => ({ connect: (n: unknown) => n, gain: { setValueAtTime: () => {}, exponentialRampToValueAtTime: () => {} } });
    class FakeContext {
      currentTime = 0;
      destination = {};
      createGain = node;
      createOscillator = () => ({ ...node(), frequency: { value: 0 }, start: (at: number) => started.push(at), stop: () => {} });
      close = () => Promise.resolve();
    }
    vi.stubGlobal("AudioContext", FakeContext);
    chime();
    expect(started).toHaveLength(2);
  });
});
