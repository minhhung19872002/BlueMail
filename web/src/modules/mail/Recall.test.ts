import { describe, expect, it } from "vitest";
import { sortRecall } from "./Recall";

describe("recall report", () => {
  it("lists recalled copies first, then the rest by address", () => {
    const r = sortRecall({ recipients: [
      { address: "z@out.test", outcome: "EXTERNAL" },
      { address: "b@acme.test", outcome: "RECALLED" },
      { address: "c@acme.test", outcome: "READ" },
      { address: "a@acme.test", outcome: "RECALLED" },
    ] });
    expect(r.map((x) => x.address)).toEqual(["a@acme.test", "b@acme.test", "c@acme.test", "z@out.test"]);
  });
});
