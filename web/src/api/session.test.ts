import { afterEach, describe, expect, it, vi } from "vitest";
import { hasServerSession } from "./session";

vi.mock("../config", () => ({ config: () => ({ apiBase: "" }) }));
afterEach(() => vi.unstubAllGlobals());

const answer = (status: number) => vi.stubGlobal("fetch", vi.fn(async () => new Response("{}", { status })));

describe("whether this browser is signed in", () => {
  it("only 401 means no: a refused person (locked mailbox, suspended organisation) was sent to sign in again and again (BUG-648)", async () => {
    answer(200);
    expect(await hasServerSession()).toBe(true);
    answer(401);
    expect(await hasServerSession()).toBe(false);
    answer(403);
    expect(await hasServerSession()).toBe(true);
  });

  it("a server in trouble is not a signed-out person", async () => {
    answer(503);
    await expect(hasServerSession()).rejects.toThrow();
  });
});
