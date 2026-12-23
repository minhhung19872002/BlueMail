import { expect, test, type Browser, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag } from "./helpers";

// docs/11 audit, batch 4: rows that still had no browser test (message list grouped by date, Favorites, search
// suggestions, task reminders). Each test undoes what it changes on the shared dev users.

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
  const sent = emma.waitForResponse((r) => r.url().includes("/send") && r.request().method() === "POST");
  await emma.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).ok()).toBeTruthy();
  await emma.close();
}

test("Message list: three lines with an avatar, grouped under Today", async ({ page, browser }) => {
  const subject = `Nhóm theo ngày ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await mailFromEmma(browser, page, subject);
  const row = page.locator(".bm-conv", { hasText: subject });
  await expect(async () => {
    await page.goto("/mail/inbox");
    await expect(row).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
  // The newest mail sits under the "Today" heading (after any pinned conversations).
  await expect(page.locator(".bm-group-hdr").filter({ hasText: "Hôm nay" })).toHaveCount(1);
  // Sender, subject and a preview line, with the sender's avatar.
  await expect(row).toContainText("Emma");
  // The three-line card with an avatar is the layout beside a reading pane (desktop); phones keep the compact row.
  if (!isPhone(page)) await expect(row.locator(".bm-avatar")).toBeVisible();
  await expectNoHorizontalScroll(page);
  const found = await call<{ items: { threadId: string; subject: string }[] }>(page, "GET", `/api/v1/mail/conversations?view=all&q=${encodeURIComponent(`subject:"${subject}"`)}`);
  await call(page, "POST", "/api/v1/mail/actions", { action: "trash", threadIds: found.items.map((c) => c.threadId) });
});

test("Favorites: a star on a folder adds it to the top of the folder pane, a second click takes it away", async ({ page }) => {
  test.skip(isPhone(page), "phones show the folder pane in a drawer with the same stars");
  await signIn(page, "minh.jensen@bluemail.test");
  // A failed earlier run may have left Sent in Favorites: start (and end) without it.
  const before = ((await call<{ favorites?: string[] }>(page, "GET", "/api/v1/me/settings")).favorites ?? []).filter((f) => f !== "/mail/sent");
  await patchSettings(page, { favorites: before });
  await page.reload();
  try {
    const add = page.getByRole("button", { name: "Thêm vào Yêu thích: Đã gửi" });
    // The star shows when the pointer is over the folder, as in Outlook.
    await page.getByRole("menuitem", { name: "Đã gửi" }).last().hover();
    const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
    await add.click();
    await saved;
    await expect(page.getByText("Yêu thích", { exact: true })).toBeVisible();
    await expect(page.getByRole("button", { name: "Bỏ khỏi Yêu thích: Đã gửi" }).first()).toHaveAttribute("aria-pressed", "true");
    const removed = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
    await page.getByRole("button", { name: "Bỏ khỏi Yêu thích: Đã gửi" }).first().click();
    await removed;
    await expect(page.getByRole("button", { name: "Bỏ khỏi Yêu thích: Đã gửi" })).toHaveCount(0);
  } finally {
    await patchSettings(page, { favorites: before });
  }
});

test("Search: suggestions while typing (a contact), and a recent search comes back", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  const box = page.getByRole("search").getByRole("combobox");
  await box.click();
  await box.fill("emma");
  const contact = page.locator(".ant-select-dropdown:visible .ant-select-item-option").filter({ hasText: "emma.smith@bluemail.test" });
  await expect(contact.first()).toBeVisible();
  await expect(contact.first()).toContainText("Người liên hệ");
  const searched = page.waitForResponse((r) => r.url().includes("/api/v1/mail/conversations") && r.url().includes("emma.smith"));
  await contact.first().click();
  await searched;
  await expect(box).toHaveValue("from:emma.smith@bluemail.test");
  // The search is remembered: an empty box offers it as a recent search.
  await box.fill("");
  await box.click();
  await expect(page.locator(".ant-select-dropdown:visible .ant-select-item-option").filter({ hasText: "Tìm gần đây" }).first()).toBeVisible();
  await expectNoHorizontalScroll(page);
});

test("Task reminder: a notice in the page when the reminder time has come", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  const title = `Nhắc việc ${tag()}`;
  const task = await call<{ id: string }>(page, "POST", "/api/v1/tasks", {
    title, notes: null, dueDate: null, important: false, completed: false, reminderAt: new Date(Date.now() - 60_000).toISOString(),
  });
  try {
    await page.reload();
    const notice = page.locator(".ant-notification-notice").filter({ hasText: title });
    await expect(notice).toBeVisible({ timeout: 30_000 });
    await expect(notice).toContainText("Nhắc việc cần làm");
    await notice.getByRole("button", { name: "Mở Việc cần làm" }).click();
    await expect(page).toHaveURL(/\/tasks/);
    await expectNoHorizontalScroll(page);
  } finally {
    await call(page, "DELETE", `/api/v1/tasks/${task.id}`);
  }
});
