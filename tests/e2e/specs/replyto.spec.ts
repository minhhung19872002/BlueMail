import { expect, test } from "@playwright/test";
import { isPhone, openCompose, signIn, tag, threadCommand } from "./helpers";

test("direct replies to: the answer goes to the Reply-To address", async ({ page, browser }) => {
  test.skip(isPhone(page), "same compose window on phones");
  const subject = `Trả lời tới ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill("minh.jensen@bluemail.test");
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Anh trả lời giúp về chị Lan nhé.");
  await page.getByRole("button", { name: "Tùy chọn thư" }).click();
  await page.getByRole("menuitem", { name: "Gửi trả lời tới…" }).click();
  const replyTo = page.getByRole("combobox", { name: "Trả lời tới" });
  await replyTo.fill("admin@bluemail.test");
  await replyTo.press("Enter");
  await expect(page.getByText("Đã lưu")).toBeVisible();
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);

  const minh = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(minh, "minh.jensen@bluemail.test");
  await expect(async () => {
    await minh.goto(`/mail/search?q=${encodeURIComponent(`subject:"${subject}"`)}`);
    await expect(minh.locator(".bm-conv-main", { hasText: subject })).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
  await minh.locator(".bm-conv-main", { hasText: subject }).click();
  await threadCommand(minh, "Trả lời").click();
  const compose = minh.locator(".bm-compose, .ant-modal").last();
  // Recipients only: the quoted header of the original names hoa as its sender.
  const recipients = compose.locator(".bm-rcpt-chips");
  await expect(recipients.getByText("admin@bluemail.test")).toBeVisible();
  await expect(recipients.getByText("emma.smith@bluemail.test")).toHaveCount(0);
  await minh.close();
});

test("resend this message: a copy of a sent message with the same recipients", async ({ page }) => {
  test.skip(isPhone(page), "same message menu on phones");
  await signIn(page, "emma.smith@bluemail.test", "/mail/sent");
  await page.locator(".bm-conv-main").first().click();
  const subject = (await page.locator("#bm-thread-subject").innerText()).trim();
  await page.locator(".bm-msg").last().getByRole("button", { name: "Thêm" }).click();
  await page.getByRole("menuitem", { name: "Gửi lại thư này" }).click();
  await expect(page.getByPlaceholder("Tiêu đề")).toHaveValue(subject);
  await expect(page.locator(".bm-rcpt-chips .ant-tag").first()).toBeVisible();
  await page.screenshot({ path: `out/resend-${page.viewportSize()?.width}.png` });
  await page.getByRole("button", { name: "Huỷ thư nháp" }).click();
});
