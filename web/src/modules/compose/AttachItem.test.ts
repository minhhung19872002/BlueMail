import { describe, expect, it } from "vitest";
import { emlName } from "./AttachItem";

describe("attach item file name", () => {
  it("uses the subject without characters file systems refuse", () => {
    expect(emlName("Báo giá: Q4/2026 <mới>")).toBe("Báo giá Q4 2026 mới.eml");
    expect(emlName(null)).toBe("message.eml");
    expect(emlName("   ")).toBe("message.eml");
    expect(emlName("x".repeat(200))).toBe("x".repeat(120) + ".eml");
  });
});
