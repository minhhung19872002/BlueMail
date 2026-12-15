import { describe, expect, it } from "vitest";
import type { ThreadMessage } from "../../api/types";
import { myVote, normalizeOptions, tally, voteOf, voteSubject } from "./Voting";

const msg = (id: string, from: string, subject: string, at: string, votingOptions: string[] | null = null, authResults: string | null = null) =>
  ({ message: { id, from: { name: null, address: from }, subject, receivedAt: at, votingOptions, authResults }, attachments: [], rawUrl: "" }) as unknown as ThreadMessage;

describe("voting buttons", () => {
  it("normalise choices like the server", () => {
    expect(normalizeOptions([" Có ", "Không", "có", "a;b", "x: y"])).toEqual(["Có", "Không", "ab", "x y"]);
    expect(normalizeOptions(["Chỉ một"])).toBeNull();
  });

  it("answer with the choice before the original subject", () => {
    expect(voteSubject("Đồng ý", "RE: Fwd: Ngân sách")).toBe("Đồng ý: Ngân sách");
    expect(voteOf("đồng ý: Ngân sách", ["Đồng ý", "Từ chối"])).toBe("Đồng ý");
    expect(voteOf("Re: Ngân sách", ["Đồng ý", "Từ chối"])).toBeNull();
  });

  it("count the latest vote of each person after the request", () => {
    const request = msg("r", "me@x.test", "Ngân sách", "2026-11-29T10:00:00Z", ["Đồng ý", "Từ chối"]);
    const all = [
      request,
      msg("1", "an@x.test", "Từ chối: Ngân sách", "2026-11-29T10:05:00Z"),
      msg("2", "binh@x.test", "Đồng ý: Ngân sách", "2026-11-29T10:06:00Z"),
      msg("3", "an@x.test", "Đồng ý: Ngân sách", "2026-11-29T10:07:00Z"),
      msg("4", "me@x.test", "Đồng ý: Ngân sách", "2026-11-29T10:08:00Z"),
      msg("5", "chi@x.test", "Re: Ngân sách", "2026-11-29T10:09:00Z"),
    ];
    expect(tally(request, all, "me@x.test")).toEqual([
      { option: "Đồng ý", voters: ["an@x.test", "binh@x.test"] },
      { option: "Từ chối", voters: [] },
    ]);
    expect(myVote(request, all, "an@x.test")).toBe("Đồng ý");
    expect(myVote(request, all, "chi@x.test")).toBeNull();
  });

  it("do not count a vote in someone else's name (BUG-200)", () => {
    const request = msg("r", "me@x.test", "Ngân sách", "2026-11-29T10:00:00Z", ["Đồng ý", "Từ chối"]);
    const all = [
      request,
      msg("1", "an@partner.test", "Từ chối: Ngân sách", "2026-11-29T10:05:00Z", null, JSON.stringify({ dmarc: "fail" })),
      msg("2", "binh@x.test", "Từ chối: Ngân sách", "2026-11-29T10:06:00Z", null, JSON.stringify({ dmarc: "none" })),
      msg("3", "chi@partner.test", "Đồng ý: Ngân sách", "2026-11-29T10:07:00Z", null, JSON.stringify({ dmarc: "none" })),
      msg("4", "dung@x.test", "Đồng ý: Ngân sách", "2026-11-29T10:08:00Z"),
    ];
    expect(tally(request, all, "me@x.test", ["x.test"])).toEqual([
      { option: "Đồng ý", voters: ["chi@partner.test", "dung@x.test"] },
      { option: "Từ chối", voters: [] },
    ]);
  });
});
