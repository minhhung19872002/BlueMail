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
  success: string;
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
    success: "#107c10",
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
    success: "#6abe39",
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
  ["success", "surface"],
  ["warning", "surface"],
];

/** Hover and pressed shades of the primary colour, and the background of a chosen menu row; checked by tokens.test.ts too. */
const shades: Record<Mode, { hover: string; active: string; chosen: string; chosenHover: string; tooltip: string; onTooltip: string }> = {
  light: { hover: "#115ea3", active: "#0f548c", chosen: "#e3f5fc", chosenHover: "#dfeffc", tooltip: "#424242", onTooltip: "#ffffff" },
  dark: { hover: "#62abf5", active: "#77b7f7", chosen: "#16324d", chosenHover: "#133049", tooltip: "#e6e8eb", onTooltip: "#04213b" },
};

type Derive = Exclude<ThemeConfig["algorithm"], unknown[] | undefined>;

/**
 * AntD computes other colours from the seed ones: in dark mode a dimmer primary under white text (3.7:1) and bluish panels,
 * and in light mode pale green, amber and hint texts. This last step puts the checked colours in their place.
 */
const checked = (mode: Mode, base: Derive): Derive => (seed, derived) => {
  const p = palettes[mode], s = shades[mode], map = base(seed, derived);
  return {
    ...map,
    // The text of a coloured tag: AntD's own is 3.4:1 (green), 3.3:1 (orange) in light mode, 3.4:1 (purple) in dark mode.
    ...(mode === "light" ? { green7: "#237804", "green-7": "#237804", orange7: "#ad4e00", "orange-7": "#ad4e00" } : { purple7: "#ab7ae0", "purple-7": "#ab7ae0" }),
    colorBgContainer: p.surface, colorBgElevated: mode === "dark" ? p.surfaceRaised : p.surface, colorBgSpotlight: s.tooltip,
    colorPrimary: p.primary, colorPrimaryHover: s.hover, colorPrimaryActive: s.active,
    colorPrimaryText: p.primary, colorPrimaryTextHover: s.hover, colorPrimaryTextActive: s.active,
    colorPrimaryBg: s.chosen, colorPrimaryBgHover: s.chosenHover,
    colorPrimaryBorder: p.primary, // the focus ring: AntD's own is 2:1 on white, 1.5:1 in dark mode
    colorLink: p.primary, colorLinkHover: s.hover, colorLinkActive: s.active,
    colorSuccess: p.success, colorSuccessText: p.success,
    colorInfo: p.primary, colorInfoText: p.primary,
    colorWarning: p.warning, colorWarningText: p.warning,
    colorError: p.danger, colorErrorText: p.danger,
    colorTextTertiary: p.textMuted,
  } as ReturnType<Derive>;
};

export function antdTheme(mode: Mode, density: "default" | "comfortable" | "compact"): ThemeConfig {
  const p = palettes[mode];
  const first = mode === "dark" ? theme.darkAlgorithm : theme.defaultAlgorithm;
  const algorithms = density === "compact" ? [first, checked(mode, theme.compactAlgorithm)] : [checked(mode, first)];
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
      colorTextPlaceholder: p.textMuted,
      colorTextLightSolid: p.onPrimary,
      colorBorder: p.border,
      colorError: p.danger,
      borderRadius: 4, // Fluent controls
      fontFamily: fontStack,
      sizeUnit: density === "comfortable" ? 5 : 4,
    },
    components: {
      Tooltip: { colorTextLightSolid: shades[mode].onTooltip },
      // A switch that is off: its word ("Off") was white on pale grey.
      Switch: { colorTextQuaternary: p.textMuted, colorTextTertiary: p.textMuted, handleBg: p.surface },
      // "Nothing here yet" in a table or a list had the colour of a disabled control.
      Table: { colorTextDisabled: p.textMuted },
      List: { colorTextDisabled: p.textMuted },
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
