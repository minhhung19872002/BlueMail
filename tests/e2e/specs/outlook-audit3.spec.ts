import { expect, test, type Browser, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag } from "./helpers";

// docs/11 audit, batch 3: rows that still had no test (print one message, open in a new window, new mail sound, calendar
// reminders). Each test undoes what it changes on the shared dev users.

async function call<T>(page: Page, method: string, path: string, body?: unknown): Promise<T> {
  return page.evaluate(async ({ method, path, body }) => {
    const r = await fetch(path, { method, headers: { "Content-Type": "application/json", "X-BlueMail-Csrf": "1" }, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await r.text();
    if (!r.ok) throw new Error(`${method} ${path}: ${r.status} ${text}`);
    return (text ? JSON.parse(text).data : null) as T;
  }, { method, path, body });
}

async function patchSettings(page: Page, patch: Record<string, unknown>): Promise<void> {
  const current = await call<Record<string, unknown>>(page, "GET", "/api/v1/me/settings");
  await call(page, "PUT", "/api/v1/me/settings", { ...current, ...patch });
}

/** emma sends minh a message through the compose window. */
async function mailFromEmma(browser: Browser, page: Page, subject: string): Promise<void> {
  const emma = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(emma, "emma.smith@bluemail.test");
  await openCompose(emma);
  const to = emma.getByRole("combobox", { name: "Tới" });
  await to.fill("minh.jensen@bluemail.test");
  await to.press("Enter");
  await expect(emma.locator(".bm-rcpt-chips").first().locator(".ant-tag")).toHaveCount(1);
  await emma.getByPlaceholder("Tiêu đề").fill(subject);
  await emma.locator(".ProseMirror").first().fill("Thư thử của đợt nghiệm thu 3.");
  const sent = emma.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await emma.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);
  await emma.close();
}

async function trashBySubject(page: Page, subject: string): Promise<void> {
  const conv = await call<{ items: { threadId: string }[] }>(page, "GET", `/api/v1/mail/conversations?view=all&q=${encodeURIComponent(`subject:"${subject}"`)}`);
  if (conv.items.length) await call(page, "POST", "/api/v1/mail/actions", { action: "trash", threadIds: conv.items.map((c) => c.threadId) });
}

test("Message menu: Print this message and Open in new window", async ({ page, browser }) => {
  const subject = `In một thư ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await mailFromEmma(browser, page, subject);
  const row = page.locator(".bm-conv", { hasText: subject });
  await expect(async () => {
    await page.goto("/mail/inbox");
    await expect(row).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
  await row.locator(".bm-conv-main").click();
  try {
    await page.evaluate(() => { (window as unknown as { printed: number }).printed = 0; window.print = () => { (window as unknown as { printed: number }).printed++; }; });
    const msg = page.locator(".bm-msg").last();
    await msg.getByRole("button", { name: "Thêm" }).click();
    await page.getByRole("menuitem", { name: "In thư này" }).click();
    await expect.poll(() => page.evaluate(() => (window as unknown as { printed: number }).printed)).toBe(1);

    const popup = page.waitForEvent("popup");
    await msg.getByRole("button", { name: "Thêm" }).click();
    await page.getByRole("menuitem", { name: "Mở trong cửa sổ mới" }).click();
    const win = await popup;
    await win.waitForLoadState();
    await expect(win.getByText(subject).first()).toBeVisible();
    await expectNoHorizontalScroll(win);
    await win.close();
  } finally {
    await trashBySubject(page, subject);
  }
});

test("Message arrival: Play a sound when new mail comes in", async ({ page, browser }) => {
  const subject = `Âm báo ${tag()}`;
  // Count the chimes: the page builds an AudioContext for each one.
  await page.addInitScript(() => {
    const w = window as unknown as { chimes: number; AudioContext: typeof AudioContext };
    w.chimes = 0;
    const Real = w.AudioContext;
    w.AudioContext = class extends Real { constructor() { super(); w.chimes++; } } as typeof AudioContext;
  });
  await signIn(page, "minh.jensen@bluemail.test", "/settings");
  const option = page.getByRole("checkbox", { name: "Phát âm báo khi có thư mới" });
  try {
    if (!(await option.isChecked())) {
      const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
      await option.click();
      await saved;
    }
    await expectNoHorizontalScroll(page);
    await page.goto("/mail/inbox");
    await expect(page.locator(".bm-conv").first()).toBeVisible();
    const before = await page.evaluate(() => (window as unknown as { chimes: number }).chimes);
    await mailFromEmma(browser, page, subject);
    await expect(page.locator(".bm-conv", { hasText: subject })).toHaveCount(1, { timeout: 90_000 });
    await expect.poll(() => page.evaluate(() => (window as unknown as { chimes: number }).chimes), { timeout: 15_000 }).toBeGreaterThan(before);
  } finally {
    await patchSettings(page, { newMailSound: false });
    await trashBySubject(page, subject);
  }
});

test("Calendar reminder: a notice in the page when the reminder time comes", async ({ page }) => {
  const title = `Nhắc họp ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test", "/calendar");
  const me = await call<{ timeZone: string }>(page, "GET", "/api/v1/me");
  const start = new Date(Date.now() + 10 * 60_000);
  start.setSeconds(0, 0);
  const event = await call<{ id: string }>(page, "POST", "/api/v1/calendar/events", {
    summary: title, location: "Phòng 3", description: null, start: start.toISOString(), end: new Date(start.getTime() + 30 * 60_000).toISOString(),
    allDay: false, timeZone: me.timeZone, recurrenceRule: null, attendees: [], reminderMinutes: 15, color: null, showAs: "BUSY", private: false,
  });
  try {
    // The page checks reminders when it loads and every minute after: 15 minutes before a start 10 minutes away is due now.
    await page.reload();
    const notice = page.locator(".ant-notification-notice", { hasText: title });
    await expect(notice).toBeVisible({ timeout: 30_000 });
    await expect(notice).toContainText("Phòng 3");
    await expectNoHorizontalScroll(page);
    if (isPhone(page)) {
      // Phones: from the top, clear of the compose button.
      const box = await notice.boundingBox();
      expect(box!.y).toBeLessThan(200);
    }
    await notice.getByRole("button", { name: "Mở lịch" }).click();
    await expect(page).toHaveURL(/\/calendar/);
    await expect(notice).toBeHidden();
  } finally {
    await call(page, "DELETE", `/api/v1/calendar/events/${event.id}`);
  }
});

test("BUG-125: Esc closes the calendar sharing dialog", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test", "/calendar");
  await page.getByRole("button", { name: "Chia sẻ" }).first().click();
  const dialog = page.getByRole("dialog", { name: "Chia sẻ lịch của tôi" });
  await expect(dialog).toBeVisible();
  await expect(dialog.getByRole("textbox", { name: "Địa chỉ email của đồng nghiệp" })).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(dialog).toBeHidden();
});

test("BUG-126: the Manage contacts menu closes after a choice, also on touch screens", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test", "/contacts");
  await page.getByRole("button", { name: "Quản lý liên hệ" }).click();
  const download = page.waitForEvent("download");
  await page.getByRole("menuitem", { name: "Xuất vCard (.vcf)" }).click();
  await download;
  await expect(page.locator(".ant-dropdown:visible")).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Liên hệ mới" })).toBeVisible();
});
