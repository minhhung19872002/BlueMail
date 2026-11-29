import { theme, type ThemeConfig } from "antd";

// The only place colours are defined (PROMPT 12, 14.13). Components read them through Ant Design tokens
// or the CSS custom properties written by applyCssVariables(); TSX files never contain colour literals.
// Pairs are checked for >= 4.5:1 contrast by tokens.test.ts in both modes.

export type Mode = "light" | "dark";

export interface Palette {
  bg: string;
  surface: string;
  surfaceRaised: string;
  text: string;
  textMuted: string;
  primary: string;
  onPrimary: string;
  border: string;
  selected: string;
  onSelected: string;
  danger: string;
  /** Stars and importance markers (icons: WCAG 1.4.11 needs 3:1; we keep 4.5:1). */
  warning: string;
}

export const palettes: Record<Mode, Palette> = {
  // Outlook (Fluent) colours: brand blue #0f6cbd, grey-blue window background, light-blue selection.
  light: {
    bg: "#eef2f7",
    surface: "#ffffff",
    surfaceRaised: "#f5f7fa",
    text: "#242424",
    textMuted: "#5c5c5c",
    primary: "#0f6cbd",
    onPrimary: "#ffffff",
    border: "#d1d1d1",
    selected: "#cfe4fa",
    onSelected: "#0c3b5e",
    danger: "#c50f1f",
    warning: "#a35200",
  },
  dark: {
    bg: "#111418",
    surface: "#1b1f24",
    surfaceRaised: "#252a31",
    text: "#e6e8eb",
    textMuted: "#b4bcc7",
    primary: "#479ef5",
    onPrimary: "#04213b",
    border: "#4a525d",
    selected: "#0f548c",
    onSelected: "#ffffff",
    danger: "#f2b8b5",
    warning: "#fdd663",
  },
};

/** Text/background pairs that must meet WCAG AA (4.5:1). */
export const contrastPairs: [keyof Palette, keyof Palette][] = [
  ["text", "bg"],
  ["text", "surface"],
  ["text", "surfaceRaised"],
  ["textMuted", "surface"],
  ["textMuted", "bg"],
  ["onPrimary", "primary"],
  ["onSelected", "selected"],
  ["primary", "surface"],
  ["danger", "surface"],
  ["warning", "surface"],
];

export function antdTheme(mode: Mode, density: "default" | "comfortable" | "compact"): ThemeConfig {
  const p = palettes[mode];
  const algorithms = [mode === "dark" ? theme.darkAlgorithm : theme.defaultAlgorithm];
  if (density === "compact") algorithms.push(theme.compactAlgorithm);
  return {
    algorithm: algorithms,
    token: {
      colorPrimary: p.primary,
      colorLink: p.primary, // AntD's default link blue is 4.1:1 on white; the primary colour passes 4.5:1
      colorBgBase: p.surface,
      colorBgLayout: p.bg,
      colorTextBase: p.text,
      // AntD derives secondary/description text with alpha, too faint on white (2.8:1); use the checked muted colour.
      colorTextSecondary: p.textMuted,
      colorTextDescription: p.textMuted,
      colorBorder: p.border,
      colorError: p.danger,
      borderRadius: 4, // Fluent controls
      fontFamily: fontStack,
      sizeUnit: density === "comfortable" ? 5 : 4,
    },
  };
}

/** System fonts per script so every language renders with native glyphs (PROMPT 14.20). */
export const fontStack =
  '"Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, "Segoe UI", Roboto, "Noto Sans", "Noto Sans CJK SC", "Noto Sans CJK JP", "Noto Sans CJK KR", ' +
  '"Noto Sans Arabic", "Noto Sans Hebrew", "Noto Sans Thai", "Helvetica Neue", Arial, sans-serif';

export function applyCssVariables(mode: Mode): void {
  const root = document.documentElement;
  for (const [k, v] of Object.entries(palettes[mode])) root.style.setProperty(`--bm-${k}`, v);
  root.style.setProperty("color-scheme", mode);
}
