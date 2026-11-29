import { describe, expect, it } from "vitest";
import { presetQuery, searchFolderPath } from "./SearchFolders";

describe("search folders", () => {
  it("turn the Outlook presets into search queries", () => {
    expect(presetQuery("unread", "ignored")).toBe("is:unread");
    expect(presetQuery("flagged", "")).toBe("is:starred");
    expect(presetQuery("large", "")).toBe("larger:1M");
    expect(presetQuery("custom", "  from:an has:attachment ")).toBe("from:an has:attachment");
  });

  it("match any of several people", () => {
    expect(presetQuery("from", "an@a.test")).toBe("from:an@a.test");
    expect(presetQuery("from", "an@a.test, binh@b.test;chi")).toBe("{from:an@a.test from:binh@b.test from:chi}");
    expect(presetQuery("from", " , ")).toBe("");
    expect(presetQuery("fromAndTo", "an@a.test")).toBe("{from:an@a.test to:an@a.test}");
  });

  it("look for any of the words or phrases typed", () => {
    expect(presetQuery("words", "hợp đồng, báo giá")).toBe('{"hợp đồng" "báo giá"}');
    expect(presetQuery("words", 'say "hi"')).toBe('"say hi"');
    expect(presetQuery("unreadOrFlagged", "")).toBe("{is:unread is:starred}");
  });

  it("open at their own path", () => {
    expect(searchFolderPath("abc")).toBe("/mail/folder/abc");
  });
});
