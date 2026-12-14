import { expect, type Page } from "@playwright/test";

/** BlueID dev sample people (BlueID docs/12 section 5, dev only) share this password; admin@ administers bluemail.test. */
export const Password = process.env.BM_E2E_BLUEID_PASSWORD ?? "Sample-User-Pass-2026";

/** Signs in through BlueID (BlueMail's BFF, docs/13) and waits for the mailbox. */
export async function signIn(page: Page, email: string, path = "/mail/inbox", locale: "vi" | "en" = "vi"): Promise<void> {
  await page.goto(path);
  await page.waitForURL((u) => u.hostname === "id.blue.test", { timeout: 30_000 });
  await page.locator("#UserName").fill(email);
  await page.getByRole("button", { name: /^(Next|Tiếp)/ }).click();
  await page.locator("input[type=password]:visible").first().fill(Password);
  await page.getByRole("button", { name: /^(Sign in|Đăng nhập)$/ }).click();
  const web = new URL(process.env.BM_WEB_URL ?? "http://localhost:5173"); // the same base URL as playwright.config.ts
  await page.waitForURL((u) => u.host === web.host && !u.pathname.startsWith("/signin-oidc"), { timeout: 30_000 });
  await expect(page.locator("main")).toBeVisible();
  // The specs read the Vietnamese interface. BlueID's sample people have English profiles, and a language chosen in BlueMail's
  // settings stays (BUG-107): choose Vietnamese once, keeping the person's other regional settings.
  const changed = await page.evaluate(async (locale) => {
    const me = (await (await fetch("/api/v1/me")).json()).data;
    if (me.locale === locale) return false;
    const body = { locale, timeZone: me.timeZone, hourCycle: me.hourCycle, weekStart: me.weekStart };
    const r = await fetch("/api/v1/me/profile", { method: "PUT", headers: { "Content-Type": "application/json", "X-BlueMail-Csrf": "1" }, body: JSON.stringify(body) });
    if (!r.ok) throw new Error(`profile ${r.status}`);
    return true;
  }, locale);
  if (changed) {
    await page.reload();
    await expect(page.locator("main")).toBeVisible();
  }
}

/** PROMPT 11: no page may scroll sideways, at either screen size. */
export async function expectNoHorizontalScroll(page: Page): Promise<void> {
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(overflow, "horizontal overflow in px").toBeLessThanOrEqual(1);
}

export const isPhone = (page: Page) => (page.viewportSize()?.width ?? 1366) < 768;

/** A short unique tag so repeated runs do not see each other's data. */
export const tag = () => Math.random().toString(36).slice(2, 8);

/** New message: the ribbon's "Thư mới" on wide screens (Outlook), the floating Compose button on phones. */
export async function openCompose(page: Page): Promise<void> {
  if (isPhone(page)) await page.getByRole("button", { name: "Soạn thư" }).last().click();
  else await page.getByRole("region", { name: "Thanh lệnh" }).getByRole("button", { name: "Thư mới" }).click();
}

/** A command on the open conversation: in the ribbon on wide screens, in the reading pane's bar on phones. */
export function threadCommand(page: Page, name: string) {
  return isPhone(page)
    ? page.locator(".bm-thread").getByRole("button", { name, exact: true })
    : page.getByRole("region", { name: "Thanh lệnh" }).getByRole("button", { name, exact: true });
}
