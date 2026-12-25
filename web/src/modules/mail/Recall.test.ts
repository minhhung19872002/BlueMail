import { describe, expect, it } from "vitest";
import { sortRecall } from "./Recall";

describe("recall report", () => {
  it("lists failures, then recalled copies, then the rest by address", () => {
    const r = sortRecall({ recipients: [
      { address: "z@out.test", outcome: "EXTERNAL" },
      { address: "b@acme.test", outcome: "RECALLED" },
      { address: "c@acme.test", outcome: "READ" },
      { address: "team@acme.test", outcome: "PARTLY" },
      { address: "a@acme.test", outcome: "RECALLED" },
      { address: "f@acme.test", outcome: "FAILED" },
    ] });
    expect(r.map((x) => x.address)).toEqual(["f@acme.test", "a@acme.test", "b@acme.test", "team@acme.test", "c@acme.test", "z@out.test"]);
  });
});
