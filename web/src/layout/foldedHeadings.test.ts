import { beforeEach, expect, it, vi } from "vitest";

const load = async () => { vi.resetModules(); return await import("./foldedHeadings"); };

beforeEach(() => localStorage.clear());

it("a folded heading stays folded at the next visit, and opens again", async () => {
  const { useFolded } = await load();
  useFolded.getState().toggle("folders-head");
  const next = (await load()).useFolded;
  expect(next.getState().folded).toEqual(["folders-head"]);
  next.getState().toggle("folders-head");
  expect((await load()).useFolded.getState().folded).toEqual([]);
});

it("what is not a list of headings in the storage is ignored", async () => {
  for (const [stored, folded] of [["{", []], ["{}", []], ['["x","fav-head",3]', ["fav-head"]]] as const) {
    localStorage.setItem("bm-folded-headings", stored);
    expect((await load()).useFolded.getState().folded).toEqual(folded);
  }
});
