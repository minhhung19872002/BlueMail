import { expect, test, type Browser, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag, threadCommand } from "./helpers";

// docs/11 audit, batch 2 (2026-12-08): mail rows marked ✅ that no test drove yet. Each test drives the feature through the UI
// and undoes what it changes on the shared dev users.

/** Calls the API with the page's session (setup and clean-up only). */
async function call<T>(page: Page, method: string, path: string, body?: unknown): Promise<T> {
  return page.evaluate(async ({ method, path, body }) => {
    const r = await fetch(path, { method, headers: { "Content-Type": "application/json", "X-BlueMail-Csrf": "1" }, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await r.text();
    if (!r.ok) throw new Error(`${method} ${path}: ${r.status} ${text}`);
    return (text ? JSON.parse(text).data : null) as T;
  }, { method, path, body });
}

/** Writes and sends a message through the compose window. */
async function send(page: Page, to: string[], subject: string, text: string): Promise<void> {
  await openCompose(page);
  const field = page.getByRole("combobox", { name: "Tới" });
  for (const [i, address] of to.entries()) {
    await field.fill(address);
    await field.press("Enter");
    await expect(page.locator(".bm-rcpt-chips").first().locator(".ant-tag")).toHaveCount(i + 1);
  }
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill(text);
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);
}

/** Waits until a conversation with this subject is in the list at `path`, and returns its row. */
async function waitForRow(page: Page, subject: string, path = "/mail/inbox") {
  const row = page.locator(".bm-conv", { hasText: subject });
  await expect(async () => {
    await page.goto(path);
    await expect(row).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
  return row;
}

/** A message from a colleague (emma) to the signed-in person (minh), opened in the reading pane. Mail to oneself would show
 *  twice (the Sent copy and the Inbox copy are separate conversations, as in Outlook). */
async function openMessageFrom(page: Page, browser: Browser, subject: string, text = "Thư thử của đợt nghiệm thu 2."): Promise<void> {
  const emma = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(emma, "emma.smith@bluemail.test");
  await send(emma, ["minh.jensen@bluemail.test"], subject, text);
  await emma.close();
  const row = await waitForRow(page, subject);
  await row.locator(".bm-conv-main").click();
  await expect(page.locator("#bm-thread-subject")).toHaveText(subject);
}

/** Signs in a second person in a page of the same size. */
async function other(browser: Browser, page: Page, email: string): Promise<Page> {
  const p = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(p, email);
  return p;
}

/** The ribbon command on wide screens, the thread bar's button (its own name) on phones. */
function command(page: Page, ribbon: string, phone: string) {
  return isPhone(page)
    ? page.locator(".bm-thread").getByRole("button", { name: phone, exact: true })
    : page.getByRole("region", { name: "Thanh lệnh" }).getByRole("button", { name: ribbon, exact: true });
}

/** Reply / Reply all / Forward: the ribbon on wide screens, the bar under the message on phones (its buttons carry an icon name). */
function respond(page: Page, name: "Trả lời" | "Trả lời tất cả" | "Chuyển tiếp") {
  return isPhone(page)
    ? page.locator(".bm-reply-bar").last().getByRole("button", { name: new RegExp("(^|\\s)" + name + "$") })
    : threadCommand(page, name);
}

/** Moves the test's conversations to Trash through the API (clean-up when the reading pane is gone). */
async function trashBySubject(page: Page, subject: string): Promise<void> {
  const conv = await call<{ items: { threadId: string }[] }>(page, "GET", `/api/v1/mail/conversations?view=all&q=${encodeURIComponent(`subject:"${subject}"`)}`);
  if (conv.items.length) await call(page, "POST", "/api/v1/mail/actions", { action: "trash", threadIds: conv.items.map((c) => c.threadId) });
}

const compose = (page: Page) => page.locator(".bm-compose, .ant-modal").last();

async function discard(page: Page): Promise<void> {
  const gone = page.waitForResponse((r) => /\/drafts\/[^/]+$/.test(new URL(r.url()).pathname) && r.request().method() === "DELETE", { timeout: 5_000 }).catch(() => null); // none when no draft was saved yet
  await page.getByRole("button", { name: "Huỷ thư nháp" }).last().click();
  await gone;
}

test("New Email, Reply, Reply All, Forward and Forward as attachment are prefilled as in Outlook", async ({ page, browser }) => {
  const subject = `Trả lời tất cả ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test");
  await send(page, ["minh.jensen@bluemail.test", "admin@bluemail.test"], subject, "Gửi hai người để thử Trả lời tất cả.");

  const minh = await other(browser, page, "minh.jensen@bluemail.test");
  try {
    const row = await waitForRow(minh, subject);
    await row.locator(".bm-conv-main").click();

    await respond(minh, "Trả lời").click();
    let chips = compose(minh).locator(".bm-rcpt-chips").first();
    await expect(chips).toContainText(/emma/i);
    await expect(chips).not.toContainText(/admin/i);
    await expect(compose(minh).getByPlaceholder("Tiêu đề")).toHaveValue(new RegExp(subject));
    await expectNoHorizontalScroll(minh);
    await discard(minh);

    await respond(minh, "Trả lời tất cả").click();
    // The sender in To, the other recipient in Cc.
    await expect(compose(minh).locator(".bm-rcpt-chips").first()).toContainText(/emma/i);
    await expect(compose(minh).locator(".bm-rcpt-chips").filter({ hasText: /admin/i })).toHaveCount(1);
    await discard(minh);

    await respond(minh, "Chuyển tiếp").click();
    await expect(compose(minh).getByPlaceholder("Tiêu đề")).toHaveValue(new RegExp(subject));
    await expect(compose(minh).locator(".bm-rcpt-chips .ant-tag")).toHaveCount(0);
    await expect(compose(minh).locator(".ProseMirror")).toContainText("Gửi hai người để thử Trả lời tất cả.");
    await discard(minh);

    // Forward as attachment: the message itself goes along as an .eml file.
    await minh.locator(".bm-msg").last().getByRole("button", { name: "Thêm" }).click();
    await minh.getByRole("menuitem", { name: "Chuyển tiếp dưới dạng tệp đính kèm" }).click();
    await expect(compose(minh).getByText(`${subject}.eml`, { exact: false })).toBeVisible();
    await discard(minh);
  } finally {
    await minh.close();
  }
});

test("Archive, Move back to the Inbox, Mark unread and Delete", async ({ page, browser }) => {
  const subject = `Lưu trữ ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await openMessageFrom(page, browser, subject);
  const row = page.locator(".bm-conv", { hasText: subject });

  const archived = page.waitForResponse((r) => r.url().includes("/api/v1/mail/") && (r.request().postData() ?? "").includes("archive"));
  await command(page, "Lưu trữ", "Lưu trữ").click();
  expect((await archived).ok()).toBeTruthy();
  await page.goto("/mail/inbox");
  await expect(row).toHaveCount(0);
  // Still in All mail.
  await waitForRow(page, subject, "/mail/all");

  if (!isPhone(page)) {
    await row.locator(".bm-conv-main").click();
    await page.getByRole("region", { name: "Thanh lệnh" }).getByRole("button", { name: "Di chuyển" }).click();
    const moved = page.waitForResponse((r) => r.url().includes("/api/v1/mail/") && (r.request().postData() ?? "").includes("moveTo"));
    await page.locator(".ant-dropdown:visible").getByRole("menuitem", { name: /Hộp thư đến/ }).click();
    expect((await moved).ok()).toBeTruthy();
  } else {
    // Phones: the same move through the API, so the rest of the test runs from the Inbox.
    const conv = await call<{ items: { threadId: string }[] }>(page, "GET", `/api/v1/mail/conversations?view=all&q=${encodeURIComponent(`subject:"${subject}"`)}`);
    const labels = await call<{ labels: { id: string; systemKey: string | null }[] }>(page, "GET", "/api/v1/mail/labels");
    expect(conv.items.length).toBe(1);
    await call(page, "POST", "/api/v1/mail/actions", { action: "moveTo", threadIds: conv.items.map((c) => c.threadId), labelId: labels.labels.find((l) => l.systemKey === "INBOX")!.id });
  }
  await waitForRow(page, subject);

  await row.locator(".bm-conv-main").click();
  const unread = page.waitForResponse((r) => r.url().endsWith("/api/v1/mail/actions") && (r.request().postData() ?? "").includes("markUnread"));
  await command(page, "Chưa đọc", "Đánh dấu là chưa đọc").click();
  expect((await unread).ok()).toBeTruthy();
  await page.goto("/mail/inbox?f=unread");
  await expect(row).toHaveCount(1);

  await row.locator(".bm-conv-main").click();
  // Wait for the action: going to another page right after the click can cancel the request.
  const trashed = page.waitForResponse((r) => r.url().endsWith("/api/v1/mail/actions") && (r.request().postData() ?? "").includes("\"trash\""));
  await command(page, "Xoá", "Xoá").click();
  expect((await trashed).ok()).toBeTruthy();
  await page.goto("/mail/inbox");
  await expect(row).toHaveCount(0);
  await waitForRow(page, subject, "/mail/trash");
  await expectNoHorizontalScroll(page);
});

test("Junk: report a message as junk, then Not junk brings it back without trusting the sender", async ({ page, browser }) => {
  const subject = `Rác thử ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await openMessageFrom(page, browser, subject);
  const row = page.locator(".bm-conv", { hasText: subject });
  // Leaving the page at once would cancel the request.
  const reported = page.waitForResponse((r) => r.url().includes("/api/v1/mail/actions") && r.request().postDataJSON()?.action === "spam");
  if (isPhone(page)) {
    await page.locator(".bm-thread").getByRole("button", { name: "Báo cáo thư rác", exact: true }).click();
  } else {
    await page.getByRole("region", { name: "Thanh lệnh" }).getByRole("button", { name: "Báo cáo" }).click();
    await page.getByRole("menuitem", { name: "Báo cáo thư rác" }).click();
  }
  expect((await reported).ok()).toBeTruthy();
  await page.goto("/mail/inbox");
  await expect(row).toHaveCount(0);
  await waitForRow(page, subject, "/mail/spam");
  await row.locator(".bm-conv-main").click();
  const back = page.waitForResponse((r) => r.url().includes("/api/v1/mail/actions") && r.request().postDataJSON()?.action === "notSpam");
  await command(page, "Không phải thư rác", "Không phải thư rác").click();
  if (isPhone(page)) {
    // The reading pane's Not junk also offers to trust the sender (Outlook); the ribbon's only moves the message back.
    const ask = page.getByRole("dialog").filter({ hasText: "Luôn tin thư từ" });
    await expect(ask).toBeVisible();
    await ask.getByRole("button", { name: "Để sau" }).click();
  }
  expect((await back).ok()).toBeTruthy();
  await waitForRow(page, subject);
  await expectNoHorizontalScroll(page);
  // Clean up: the test message goes to Trash.
  await row.locator(".bm-conv-main").click();
  await command(page, "Xoá", "Xoá").click();
});

test("Sweep: move everything from a sender out of the Inbox (the request is checked, not run on the shared user)", async ({ page, browser }) => {
  const subject = `Dọn sạch ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await openMessageFrom(page, browser, subject);
  let job: Record<string, unknown> | null = null;
  await page.route("**/api/v1/mail/bulk-jobs", async (route) => {
    job = route.request().postDataJSON();
    await route.fulfill({ json: { success: true, data: { id: "00000000-0000-4000-8000-000000000002", status: "DONE", done: 0, total: 0 } } });
  });
  try {
    await page.locator(".bm-thread").getByRole("button", { name: "Dọn sạch" }).click();
    const dialog = page.getByRole("dialog", { name: "Dọn sạch" });
    await expect(dialog.getByText("Chỉ những hội thoại cũ hơn 10 ngày")).toBeVisible();
    await expectNoHorizontalScroll(page);
    await dialog.getByRole("button", { name: "Dọn sạch" }).click();
    await expect.poll(() => job, { timeout: 15_000 }).not.toBeNull();
    expect(JSON.stringify(job)).toContain("emma.smith@bluemail.test");
  } finally {
    await page.unroute("**/api/v1/mail/bulk-jobs");
    // The dialog closed the conversation: the test message goes to Trash through the API.
    const conv = await call<{ items: { threadId: string }[] }>(page, "GET", `/api/v1/mail/conversations?view=all&q=${encodeURIComponent(`subject:"${subject}"`)}`);
    await call(page, "POST", "/api/v1/mail/actions", { action: "trash", threadIds: conv.items.map((c) => c.threadId) });
  }
});

test("Ignore conversation (mute) and back", async ({ page, browser }) => {
  const subject = `Tắt tiếng ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await openMessageFrom(page, browser, subject);
  const more = page.locator(".bm-thread .bm-list-toolbar").getByRole("button", { name: "Thêm", exact: true });
  const muted = page.waitForResponse((r) => r.url().includes("/api/v1/mail/") && (r.request().postData() ?? "").includes("\"mute\""));
  await more.click();
  await page.getByRole("menuitem", { name: "Tắt tiếng" }).click();
  expect((await muted).ok()).toBeTruthy();
  // A muted conversation leaves the Inbox; search still finds it, and Unmute is offered.
  await page.goto("/mail/inbox");
  await expect(page.locator(".bm-conv", { hasText: subject })).toHaveCount(0);
  await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"${subject}"`)}`);
  await page.locator(".bm-conv-main", { hasText: subject }).first().click();
  await page.locator(".bm-thread .bm-list-toolbar").getByRole("button", { name: "Thêm", exact: true }).click();
  const unmuted = page.waitForResponse((r) => r.url().includes("/api/v1/mail/") && (r.request().postData() ?? "").includes("unmute"));
  await page.getByRole("menuitem", { name: "Bật tiếng" }).click();
  expect((await unmuted).ok()).toBeTruthy();
  await command(page, "Xoá", "Xoá").click();
});

test("Categorize: a colour label from the ribbon", async ({ page, browser }) => {
  test.skip(isPhone(page), "phones label through the conversation's label menu (Phase 4 tests)");
  const name = `Nhãn ${tag()}`;
  const subject = `Phân loại ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  const labelId = await call<string>(page, "POST", "/api/v1/mail/labels", { name, colorBg: "#2e7d32", colorText: "#ffffff", parentId: null });
  try {
    await openMessageFrom(page, browser, subject);
    await page.getByRole("region", { name: "Thanh lệnh" }).getByRole("button", { name: "Phân loại" }).click();
    const labelled = page.waitForResponse((r) => r.url().includes("/api/v1/mail/") && (r.request().postData() ?? "").includes("addLabel"));
    await page.locator(".ant-dropdown:visible").getByRole("menuitem", { name }).click();
    expect((await labelled).ok()).toBeTruthy();
    await page.goto("/mail/inbox");
    await expect(page.locator(".bm-conv", { hasText: subject })).toContainText(name);
    await page.locator(".bm-conv", { hasText: subject }).locator(".bm-conv-main").click();
    await command(page, "Xoá", "Xoá").click();
  } finally {
    await call(page, "DELETE", `/api/v1/mail/labels/${labelId}`);
  }
});

test("Schedule send: the message waits in Scheduled and Cancel sending brings it back as a draft", async ({ page }) => {
  const subject = `Hẹn giờ ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  const me = await call<{ email: string }>(page, "GET", "/api/v1/me");
  await openCompose(page);
  const field = page.getByRole("combobox", { name: "Tới" });
  await field.fill(me.email);
  await field.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Gửi sáng mai.");
  await page.getByRole("button", { name: "Tuỳ chọn gửi khác" }).click();
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("menuitem", { name: /^Sáng mai · / }).click();
  const req = (await sent).request().postDataJSON() as { scheduleAt?: string };
  expect(req.scheduleAt).toBeTruthy();
  expect(new Date(req.scheduleAt!).getTime()).toBeGreaterThan(Date.now() + 60 * 60_000);

  const row = await waitForRow(page, subject, "/mail/scheduled");
  await row.locator(".bm-conv-main").click();
  await expect(page.getByText(/^Đã lên lịch gửi lúc /)).toBeVisible();
  await expectNoHorizontalScroll(page);
  await page.getByRole("button", { name: "Huỷ gửi" }).click();
  await expect(compose(page).getByPlaceholder("Tiêu đề")).toHaveValue(subject);
  await discard(page);
  await page.goto("/mail/scheduled");
  await expect(page.locator(".bm-conv", { hasText: subject })).toHaveCount(0);
});

test("Message details (mailed-by, security), View message source and Save as EML", async ({ page, browser }) => {
  const subject = `Chi tiết ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await openMessageFrom(page, browser, subject);
  const msg = page.locator(".bm-msg").last();
  await msg.getByRole("button", { name: "Xem chi tiết" }).click();
  await expect(page.getByText("Tiêu đề").last()).toBeVisible();
  await expect(page.getByText(subject).last()).toBeVisible();
  await page.keyboard.press("Escape");

  await msg.getByRole("button", { name: "Thêm" }).click();
  await page.getByRole("menuitem", { name: "Hiển thị thư gốc" }).click();
  const original = page.getByRole("dialog", { name: "Hiển thị thư gốc" });
  await expect(original).toContainText("From: Emma");
  await expect(original).toContainText("Message-ID:");
  const raw = await original.getByRole("link", { name: /Tải thư/ }).getAttribute("href");
  const eml = await page.request.get(raw!);
  expect(eml.status()).toBe(200);
  expect((await eml.text())).toContain("Message-ID:");
  await expectNoHorizontalScroll(page);
  await page.keyboard.press("Escape");
  await trashBySubject(page, subject);
});

test("Clean Up conversation: nothing to clean in a single message", async ({ page, browser }) => {
  const subject = `Dọn dẹp ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await openMessageFrom(page, browser, subject);
  await page.locator(".bm-thread .bm-list-toolbar").getByRole("button", { name: "Thêm", exact: true }).click();
  await page.getByRole("menuitem", { name: "Dọn dẹp hội thoại" }).click();
  await expect(page.getByText("Không có gì để dọn")).toBeVisible();
  await command(page, "Xoá", "Xoá").click();
});
