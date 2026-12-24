import { describe, expect, it } from "vitest";
import { lastSender } from "./InboxTabs";

describe("the rule offered after moving mail to another tab", () => {
  it("is for the sender, not for the person who answered (BUG-664)", () => {
    expect(lastSender(["News@shop.test", "lan@bluemail.test"], ["Lan@bluemail.test"])).toEqual(["news@shop.test"]);
    expect(lastSender(["an@a.test", "binh@b.test"], ["lan@bluemail.test"])).toEqual(["binh@b.test"]);
    expect(lastSender(["lan@bluemail.test"], ["lan@bluemail.test"])).toEqual([]);
  });
});
