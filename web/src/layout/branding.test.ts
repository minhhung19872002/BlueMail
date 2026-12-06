import { describe, expect, it } from "vitest";
import { parseBranding, textOn } from "./branding";

describe("branding", () => {
  it("keeps only an https logo and a #rrggbb colour", () => {
    expect(parseBranding('{"logoUrl":"https://acme.vn/logo.png","accentColor":"#0f6cbd"}')).toEqual({ logoUrl: "https://acme.vn/logo.png", accentColor: "#0f6cbd" });
    expect(parseBranding('{"logoUrl":"http://acme.vn/logo.png","accentColor":"red"}')).toEqual({ logoUrl: undefined, accentColor: undefined });
    expect(parseBranding("not json")).toEqual({});
    expect(parseBranding(undefined)).toEqual({ logoUrl: undefined, accentColor: undefined });
  });

  it("writes black on light colours and white on dark ones", () => {
    expect(textOn("#ffd700")).toBe("#000000");
    expect(textOn("#0f6cbd")).toBe("#ffffff");
    expect(textOn("#000000")).toBe("#ffffff");
  });
});

describe("withBranding", () => {
  it("sets and removes the logo and colour, keeping other keys", async () => {
    const { withBranding } = await import("./branding");
    expect(JSON.parse(withBranding('{"x":1,"logoUrl":"https://a/b.png"}', "", "#ABCDEF"))).toEqual({ x: 1, accentColor: "#abcdef" });
    expect(JSON.parse(withBranding("broken", " https://a/l.png ", undefined))).toEqual({ logoUrl: "https://a/l.png" });
  });
});
