import { describe, expect, it } from "vitest";
import { theme } from "antd";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { antdTheme, contrastPairs, palettes } from "./tokens";

// WCAG 2.1 relative luminance and contrast ratio, computed - not eyeballed (PROMPT 14.14).
function luminance(hex: string): number {
  const n = parseInt(hex.slice(1), 16);
  const channels = [(n >> 16) & 255, (n >> 8) & 255, n & 255].map((c) => {
    const s = c / 255;
    return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * channels[0]! + 0.7152 * channels[1]! + 0.0722 * channels[2]!;
}

export function contrast(a: string, b: string): number {
  const [l1, l2] = [luminance(a), luminance(b)].sort((x, y) => y - x) as [number, number];
  return (l1 + 0.05) / (l2 + 0.05);
}

describe("theme contrast", () => {
  for (const mode of ["light", "dark"] as const) {
    for (const [fg, bg] of contrastPairs) {
      it(`${mode}: ${fg} on ${bg} >= 4.5:1`, () => {
        expect(contrast(palettes[mode][fg], palettes[mode][bg])).toBeGreaterThanOrEqual(4.5);
      });
    }
  }
});

// What AntD really draws: it computes its own colours from the seed ones, so checking the palette alone is not enough.
describe("AntD colours", () => {
  /** `#rrggbb`; an `rgba()` colour is laid over an opaque one. */
  const solid = (c: string, over: string): string => {
    const m = /^rgba?\((\d+), ?(\d+), ?(\d+)(?:, ?([\d.]+))?\)$/.exec(c);
    if (!m) return c.length === 4 ? "#" + [...c.slice(1)].map((x) => x + x).join("") : c;
    const a = Number(m[4] ?? 1);
    return "#" + [1, 2, 3].map((i) => Math.round(Number(m[i]) * a + parseInt(over.slice(2 * i - 1, 2 * i + 1), 16) * (1 - a)).toString(16).padStart(2, "0")).join("");
  };
  const pairs: [string, string][] = [
    ...["colorText", "colorTextSecondary", "colorTextTertiary", "colorTextDescription", "colorTextPlaceholder", "colorIcon", "colorPrimary", "colorPrimaryHover",
      "colorPrimaryActive", "colorLink", "colorLinkHover", "colorSuccess", "colorWarning", "colorError", "colorInfo"]
      .flatMap((fg): [string, string][] => [[fg, "colorBgContainer"], [fg, "colorBgElevated"]]),
    ["colorTextLightSolid", "colorPrimary"], ["colorTextLightSolid", "colorPrimaryHover"], ["colorTextLightSolid", "colorPrimaryActive"],
    ["colorTextLightSolid", "colorError"], ["colorTextLightSolid", "colorTextPlaceholder"], // danger button, avatar
    ["colorPrimary", "controlItemBgActive"], ["colorPrimary", "controlItemBgActiveHover"], ["colorText", "controlItemBgActive"],
    ["colorSuccess", "colorSuccessBg"], ["colorWarning", "colorWarningBg"], ["colorError", "colorErrorBg"], ["colorInfo", "colorInfoBg"],
    ...["blue", "green", "red", "orange", "purple"].map((c): [string, string] => [`${c}7`, `${c}1`]), // the tag colours in use
  ];
  for (const mode of ["light", "dark"] as const) for (const density of ["default", "comfortable", "compact"] as const) {
    it(`${mode}, ${density}: texts >= 4.5:1, the focus ring >= 3:1`, () => {
      const config = antdTheme(mode, density);
      const token = theme.getDesignToken(config) as unknown as Record<string, string>;
      const ratio = (fg: string, bg: string) => {
        const back = solid(token[bg]!, palettes[mode].surface);
        return contrast(solid(token[fg]!, back), back);
      };
      expect(pairs.filter(([fg, bg]) => ratio(fg, bg) < 4.5).map(([fg, bg]) => `${fg} on ${bg} ${ratio(fg, bg).toFixed(2)}`)).toEqual([]);
      expect(ratio("colorPrimaryBorder", "colorBgContainer")).toBeGreaterThanOrEqual(3);
      expect(contrast(solid(config.components?.Tooltip?.colorTextLightSolid ?? token.colorTextLightSolid!, "#000000"), solid(token.colorBgSpotlight!, "#ffffff"))).toBeGreaterThanOrEqual(4.5);
      const off = solid(config.components?.Switch?.colorTextQuaternary ?? token.colorTextQuaternary!, palettes[mode].surface);
      expect(contrast(solid(token.colorTextLightSolid!, off), off)).toBeGreaterThanOrEqual(4.5);
    });
  }
});

describe("styles.css", () => {
  it("uses only colour variables that exist", () => {
    // AntD writes no CSS variables here, and an unknown --bm- one falls back to a colour of one mode only.
    const css = readFileSync(join(__dirname, "..", "styles.css"), "utf8");
    const used = [...css.matchAll(/var\((--(?:ant|bm)-[\w-]+)/g)].map((m) => m[1]!);
    const known = new Set([...Object.keys(palettes.light).map((k) => `--bm-${k}`), "--bm-cal-color", "--bm-cal-days", "--bm-cal-gutters", "--bm-hour-px", "--bm-slot-px"]);
    expect(used.length).toBeGreaterThan(50);
    expect([...new Set(used)].filter((v) => !known.has(v))).toEqual([]);
  });
});

describe("label palette", () => {
  it("white text is readable on every label colour (WCAG AA 4.5:1)", async () => {
    const { labelPalette } = await import("../modules/mail/labels");
    for (const c of labelPalette) expect(contrast(c, "#ffffff"), c).toBeGreaterThanOrEqual(4.5);
  });
});
