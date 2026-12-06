/** The organisation's branding (tenant JSON, set by BlueMail's platform console or BlueAdmin, docs/15 P-MAIL-08). */
export function parseBranding(json: string | undefined): { logoUrl?: string; accentColor?: string } {
  try {
    const v = JSON.parse(json ?? "{}") as Record<string, unknown>;
    return {
      logoUrl: typeof v.logoUrl === "string" && v.logoUrl.startsWith("https://") ? v.logoUrl : undefined,
      accentColor: typeof v.accentColor === "string" && /^#[0-9a-fA-F]{6}$/.test(v.accentColor) ? v.accentColor : undefined,
    };
  } catch {
    return {};
  }
}

/** Black or white, whichever reads better on the colour (WCAG relative luminance). */
export function textOn(hex: string): string {
  const channel = (i: number) => {
    const c = parseInt(hex.slice(i, i + 2), 16) / 255;
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  };
  const l = 0.2126 * channel(1) + 0.7152 * channel(3) + 0.0722 * channel(5);
  return (l + 0.05) / 0.05 > 1.05 / (l + 0.05) ? "#000000" : "#ffffff";
}

export const accentPattern = /^#[0-9a-fA-F]{6}$/;

/** The branding JSON with the logo and accent colour set (an empty value removes it); other keys stay. */
export function withBranding(json: string | undefined, logoUrl: string | undefined, accentColor: string | undefined): string {
  let v: Record<string, unknown> = {};
  try {
    const parsed: unknown = JSON.parse(json ?? "{}");
    if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) v = parsed as Record<string, unknown>;
  } catch {
    v = {};
  }
  const next: Record<string, unknown> = { ...v };
  delete next.logoUrl;
  delete next.accentColor;
  if (logoUrl?.trim()) next.logoUrl = logoUrl.trim();
  if (accentColor?.trim()) next.accentColor = accentColor.trim().toLowerCase();
  return JSON.stringify(next);
}
