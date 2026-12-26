import { expect, test } from "@playwright/test";
import { isPhone, openCompose, signIn, tag } from "./helpers";

test("delivery receipt: the sender gets a success report", async ({ page }) => {
  test.skip(isPhone(page), "same compose window on phones");
  const subject = `Xác nhận chuyển ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  for (const a of ["minh.jensen@bluemail.test", "nguon@doitac.test"]) {
    await to.fill(a);
    await to.press("Enter");
    await expect(page.locator(".bm-rcpt-chips").getByText(a)).toBeVisible();
  }
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Hợp đồng đã ký, anh xem giúp.");
  await page.getByRole("button", { name: "Tùy chọn thư" }).click();
  await page.getByRole("menuitem", { name: "Yêu cầu xác nhận đã chuyển" }).click();
  await page.keyboard.press("Escape");
  await expect(page.getByText("Đã lưu")).toBeVisible();
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);

  // Our own recipient is reported by BlueMail itself; doitac.test's Postfix reports the other one (RFC 3461).
  await expect(async () => {
    await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"Delivery Status Notification (Success)" "${subject}"`)}`);
    await expect(page.locator(".bm-conv-main").first()).toBeVisible({ timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
  await page.locator(".bm-conv-main").first().click();
  await expect(page.getByText("minh.jensen@bluemail.test: 250 2.0.0 delivered to the mailbox").first()).toBeVisible();
  await page.screenshot({ path: `out/delivery-receipt-${page.viewportSize()?.width}.png` });

  // doitac.test's Postfix was asked with NOTIFY=SUCCESS. Its report reaches the return path unsigned from a p=reject domain: BlueMail
  // tells the sender in its own words (BUG-1025).
  await expect(async () => {
    await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"Delivery Status Notification (Success)" "${subject}" "reported by the mail server of doitac.test"`)}`);
    await expect(page.locator(".bm-conv-main").first()).toBeVisible({ timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
});
