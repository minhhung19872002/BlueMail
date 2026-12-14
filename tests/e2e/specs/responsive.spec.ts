import { expect, test, type Page } from "@playwright/test";
import { isPhone, signIn } from "./helpers";

// Layout audit: every main screen at four sizes, light and dark. A screen fails when the page scrolls sideways, when something
// visible sticks out of the viewport, or when a button's text does not fit in the button. Screenshots go to out/responsive.
const sizes = [
  { name: "375", width: 375, height: 812 },
  { name: "768", width: 768, height: 1024 },
  { name: "1366", width: 1366, height: 768 },
  { name: "1920", width: 1920, height: 1080 },
] as const;

const screens: { name: string; path: string; ready?: (page: Page) => Promise<void> }[] = [
  { name: "inbox", path: "/mail/inbox" },
  { name: "conversation", path: "/mail/inbox", ready: openFirstConversation },
  { name: "sent", path: "/mail/sent" },
  { name: "settings", path: "/settings" },
  { name: "signatures", path: "/settings/signatures" },
  { name: "filters", path: "/settings/filters" },
  { name: "vacation", path: "/settings/vacation" },
  { name: "storage", path: "/settings/storage" },
  { name: "forwarding", path: "/settings/forwarding" },
  { name: "sessions", path: "/settings/sessions" },
  { name: "contacts", path: "/contacts" },
  { name: "calendar", path: "/calendar" },
  { name: "tasks", path: "/tasks" },
  { name: "admin", path: "/admin" },
];

async function openFirstConversation(page: Page): Promise<void> {
  const row = page.locator(".bm-conv-main").first();
  if (await row.isVisible().catch(() => false)) {
    await row.click();
    await page.waitForTimeout(800);
  }
}

/** Problems on the current page: sideways scrolling, visible elements outside the viewport, button text cut off. */
async function layoutProblems(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const out: string[] = [];
    const vw = document.documentElement.clientWidth;
    const doc = document.documentElement.scrollWidth - vw;
    if (doc > 1) out.push(`page scrolls sideways by ${doc}px`);
    const describe = (el: Element) => {
      const h = el as HTMLElement;
      const label = (h.getAttribute("aria-label") ?? h.innerText ?? "").trim().replace(/\s+/g, " ").slice(0, 40);
      const cls = typeof h.className === "string" ? h.className.split(/\s+/).filter(Boolean).slice(0, 2).join(".") : "";
      return `${el.tagName.toLowerCase()}${cls ? "." + cls : ""}${label ? ` "${label}"` : ""}`;
    };
    const visible = (el: Element) => {
      const s = getComputedStyle(el);
      return s.visibility !== "hidden" && s.display !== "none" && Number(s.opacity) > 0;
    };
    // Inside a box that scrolls sideways on purpose (tables, ribbons, tab bars), sticking out of the viewport is expected.
    const scrolledAway = (el: Element) => {
      for (let p = el.parentElement; p && p !== document.body; p = p.parentElement) {
        const ox = getComputedStyle(p).overflowX;
        if (ox === "auto" || ox === "scroll") return true;
        if ((ox === "hidden" || ox === "clip") && p.getBoundingClientRect().right <= vw + 1) return true;
      }
      return false;
    };
    const seen = new Set<Element>();
    for (const el of Array.from(document.body.querySelectorAll("*"))) {
      if (!visible(el)) continue;
      const r = el.getBoundingClientRect();
      if (r.width === 0 || r.height === 0 || r.bottom < 0) continue;
      if ((r.right > vw + 1 || r.left < -1) && !scrolledAway(el)) {
        // Report the outermost offender only.
        let parentOut = false;
        for (let p = el.parentElement; p; p = p.parentElement) if (seen.has(p)) parentOut = true;
        seen.add(el);
        if (!parentOut) out.push(`outside the viewport (${Math.round(r.left)}..${Math.round(r.right)} of ${vw}): ${describe(el)}`);
      }
      // Text cut to a stub ("forge…"): the box it lives in was squeezed by its neighbours.
      if (el.childElementCount === 0 && getComputedStyle(el).textOverflow === "ellipsis") {
        const h = el as HTMLElement;
        if (h.scrollWidth > h.clientWidth + 1 && h.clientWidth < 48 && h.innerText.trim().length > 3) {
          out.push(`text squeezed to ${h.clientWidth}px: ${describe(el)}`);
        }
      }
      if ((el.tagName === "BUTTON" || el.getAttribute("role") === "button") && !scrolledAway(el)) {
        const h = el as HTMLElement;
        const s = getComputedStyle(h);
        if (h.scrollWidth > h.clientWidth + 1 && s.overflowX === "visible" && s.textOverflow !== "ellipsis" && h.innerText.trim()) {
          out.push(`text wider than its button (${h.scrollWidth} > ${h.clientWidth}): ${describe(el)}`);
        }
      }
    }
    return out.slice(0, 15);
  });
}

// Vietnamese (longer words) in both schemes, English (the default language) in light.
for (const [scheme, lang] of [["light", "vi"], ["dark", "vi"], ["light", "en"]] as const) {
  test(`No screen breaks its layout at 375/768/1366/1920 (${scheme}, ${lang})`, async ({ page }) => {
    test.skip(isPhone(page), "the sizes are set here; the desktop project runs it once");
    test.setTimeout(900_000);
    await page.emulateMedia({ colorScheme: scheme });
    // Other specs read the Vietnamese interface; their sign-in switches admin@ back.
    await signIn(page, "admin@bluemail.test", "/mail/inbox", lang);
    // The layout follows the device's light/dark choice only when the account says SYSTEM.
    const theme = await page.evaluate(async () => (await (await fetch("/api/v1/me/settings")).json()).data?.theme);
    expect(theme ?? "SYSTEM", "admin@'s theme setting").toBe("SYSTEM");

    const failures: string[] = [];
    for (const size of sizes) {
      await page.setViewportSize({ width: size.width, height: size.height });
      for (const screen of screens) {
        await page.goto(screen.path);
        await expect(page.locator("main")).toBeVisible();
        await page.waitForLoadState("networkidle").catch(() => undefined);
        await page.waitForTimeout(500);
        if (screen.ready) await screen.ready(page);
        const problems = await layoutProblems(page);
        await page.screenshot({ path: `out/responsive/${size.name}-${scheme}-${lang}-${screen.name}.png` });
        for (const p of problems) failures.push(`${size.name} ${scheme} ${lang} ${screen.name}: ${p}`);
      }
    }
    expect(failures, failures.join("\n")).toEqual([]);
  });
}
