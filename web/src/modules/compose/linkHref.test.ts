import { describe, expect, it } from "vitest";
import { linkHref } from "./compose";

describe("the address of a link typed in the editor (BUG-666)", () => {
  it.each([
    [" https://a.test/x ", "https://a.test/x"],
    ["a.test/x", "https://a.test/x"],
    ["an@a.test", "mailto:an@a.test"],
    ["tel:+84901", "tel:+84901"],
    ["https://a.test/@an", "https://a.test/@an"],
    ["a.test/@an", "https://a.test/@an"],
    ["  ", null],
  ])("%s", (typed, href) => expect(linkHref(typed)).toBe(href));
});
