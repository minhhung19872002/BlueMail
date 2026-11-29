import { describe, expect, it } from "vitest";
import { baseSubject, createRulePath, ruleCriteria } from "./rules";

describe("create rule from a message", () => {
  it("writes the condition in the search language", () => {
    expect(ruleCriteria("from", "an@doitac.vn")).toBe("from:an@doitac.vn");
    expect(ruleCriteria("subject", baseSubject("RE: Fwd: Báo giá \"quý IV\""))).toBe('subject:"Báo giá quý IV"');
    expect(ruleCriteria("subject", "  ")).toBe("");
    expect(createRulePath("from:a@b.c")).toBe("/settings/filters?criteria=from%3Aa%40b.c");
  });
});
