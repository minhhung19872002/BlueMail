import { expect, test, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag, threadCommand } from "./helpers";

/** Conversations and queued changes in this origin's offline copy (D32). */
async function copySize(page: Page): Promise<{ threads: number; queue: number; key: boolean }> {
  return page.evaluate(() => new Promise((resolve, reject) => {
    const req = indexedDB.open("bm-offline", 1);
    req.onupgradeneeded = () => {
      for (const s of ["meta", "threads", "attachments", "queue"]) req.result.createObjectStore(s);
    };
    req.onerror = () => reject(req.error);
    req.onsuccess = () => {
      const tx = req.result.transaction(["threads", "queue", "meta"], "readonly");
      const threads = tx.objectStore("threads").count();
      const queue = tx.objectStore("queue").count();
      const key = tx.objectStore("meta").get("key");
      tx.oncomplete = () => {
        resolve({ threads: threads.result, queue: queue.result, key: key.result !== undefined });
        req.result.close();
      };
    };
  }));
}

/** Navigation inside the app (no page load: the dev server cannot serve one offline). */
async function inApp(page: Page, path: string) {
  await page.evaluate((p) => {
    history.pushState({}, "", p);
    dispatchEvent(new PopStateEvent("popstate"));
  }, path);
}

test("offline mail: read, search, act and write without a connection; sent when back; wiped when the session ends", async ({ page, context }) => {
  test.skip(isPhone(page), "the flow is the same on phones; one run is enough for the network emulation");
  const subject = `Ngoai tuyen ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/settings");

  // Turn it on for this device: the last 7 days are copied, encrypted.
  await page.getByRole("switch", { name: "Dùng thư ngoại tuyến trên thiết bị này" }).click();
  await page.getByRole("combobox", { name: "Lưu thư" }).click({ force: true });
  await page.getByTitle("7 ngày gần nhất").click();
  await expect(page.locator(".bm-offline-status")).toContainText(/(^|\D)[1-9][\d.]* hội thoại trên thiết bị/, { timeout: 60_000 }); // "0" while the copy is made anew for 7 days
  const before = await copySize(page);
  expect(before.threads).toBeGreaterThan(0);
  expect(before.key).toBe(true);

  // Pick a conversation to read offline while still online (its subject is what the search looks for).
  await inApp(page, "/mail/inbox");
  const first = page.locator(".bm-conv-main").first();
  await expect(first).toBeVisible();
  const known = ((await first.locator(".bm-conv-subject, [class*=subject]").first().textContent()) ?? "").trim();
  const pinnedOnServer = () => page.evaluate(async (s) => {
    const r = await fetch(`/api/v1/mail/conversations?view=all&q=${encodeURIComponent(`subject:"${s}"`)}`);
    const items = (await r.json()).data.items as { pinned: boolean }[];
    return items.some((i) => i.pinned);
  }, known);
  expect(await pinnedOnServer(), "pick a conversation that is not pinned").toBe(false);

  await context.setOffline(true);
  await expect(page.locator(".bm-offline-banner")).toBeVisible();
  await first.click();
  await expect(page.locator(".bm-thread")).toBeVisible();
  await expect(page.locator(".bm-thread")).toContainText(known.slice(0, 20));

  // Act on it: the change shows at once and waits in the queue.
  const row = page.locator("li", { has: page.locator(".bm-conv-main", { hasText: known }) }).first();
  await row.hover();
  await row.getByRole("button", { name: "Ghim", exact: true }).click();
  await expect(threadCommand(page, "Bỏ ghim")).toBeVisible();
  expect((await copySize(page)).queue).toBeGreaterThan(0);

  // Search runs on the copy.
  const word = known.split(/\s+/).find((w) => w.length >= 4) ?? known;
  const box = page.getByRole("combobox", { name: "Tìm thư" });
  await box.fill(word);
  await box.press("Enter");
  await expect(page.locator(".bm-conv-main", { hasText: word }).first()).toBeVisible();

  // Write a message offline: it waits on the device.
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill("emma.smith@bluemail.test");
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Viết khi mất mạng");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  await expect(page.getByText("Thư sẽ được gửi khi có mạng lại")).toBeVisible();
  await expect(page.locator(".bm-offline-banner")).toContainText(/thay đổi sẽ được gửi/);
  expect((await copySize(page)).queue).toBeGreaterThan(0);
  await page.screenshot({ path: "out/offline-1366.png" });
  await expectNoHorizontalScroll(page);

  // Back online: what waited is sent, and the message arrives.
  await context.setOffline(false);
  await expect(page.locator(".bm-offline-banner")).toHaveCount(0, { timeout: 30_000 });
  await expect.poll(async () => (await copySize(page)).queue, { timeout: 60_000 }).toBe(0);
  try {
    expect(await pinnedOnServer()).toBe(true);
  } finally {
    // Put the shared dev mailbox back as it was.
    await page.evaluate(async (s) => {
      const r = await fetch(`/api/v1/mail/conversations?view=all&q=${encodeURIComponent(`subject:"${s}"`)}`);
      for (const i of (await r.json()).data.items as { threadId: string; pinned: boolean }[]) {
        if (i.pinned) await fetch("/api/v1/mail/actions", { method: "POST", headers: { "Content-Type": "application/json", "X-BlueMail-Csrf": "1" }, body: JSON.stringify({ action: "unpin", threadIds: [i.threadId] }) });
      }
    }, known);
  }
  await expect.poll(() => page.evaluate(async (s) => {
    const r = await fetch(`/api/v1/mail/conversations?view=all&q=${encodeURIComponent(`subject:"${s}"`)}`);
    return r.ok ? ((await r.json()).data.items as unknown[]).length : -1;
  }, subject), { timeout: 90_000, intervals: [2_000] }).toBeGreaterThan(0);

  // The session ends (revoked at BlueID, signed out elsewhere): the next call gets 401 and the copy is wiped.
  await context.clearCookies();
  await page.reload();
  await page.waitForURL((u) => u.hostname === "id.blue.test", { timeout: 30_000 });
  await page.goto("/manifest.webmanifest");
  expect(await copySize(page)).toEqual({ threads: 0, queue: 0, key: false });
});

test("offline mail on a phone: the setting and the offline banner fit the screen", async ({ page, context }) => {
  test.skip(!isPhone(page), "phone layout");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  await page.getByRole("switch", { name: "Dùng thư ngoại tuyến trên thiết bị này" }).click();
  await expect(page.locator(".bm-offline-status")).toContainText(/hội thoại trên thiết bị/, { timeout: 60_000 });
  await page.locator(".bm-offline-status").scrollIntoViewIfNeeded();
  await page.screenshot({ path: "out/offline-settings-375.png" });
  await expectNoHorizontalScroll(page);

  await inApp(page, "/mail/inbox");
  await expect(page.locator(".bm-conv-main").first()).toBeVisible();
  await context.setOffline(true);
  await expect(page.locator(".bm-offline-banner")).toBeVisible();
  await page.locator(".bm-conv-main").first().click();
  await expect(page.locator(".bm-thread")).toBeVisible();
  await page.screenshot({ path: "out/offline-375.png" });
  await expectNoHorizontalScroll(page);
  await context.setOffline(false);
});
