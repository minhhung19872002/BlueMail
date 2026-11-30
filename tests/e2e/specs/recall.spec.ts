import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, openCompose, signIn, tag } from "./helpers";

test("recall a message: the unread copy leaves the colleague's inbox", async ({ page, browser }) => {
  const subject = `Thu hồi ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill("minh.jensen@bluemail.test");
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Gửi nhầm người");
  await expect(page.getByText("Đã lưu")).toBeVisible();
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);

  await expect(async () => {
    await page.goto("/mail/sent");
    await expect(page.locator(".bm-conv-main", { hasText: subject })).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
  await page.locator(".bm-conv-main", { hasText: subject }).click();

  await page.locator(".bm-msg").last().getByRole("button", { name: "Thêm" }).click();
  await page.getByRole("menuitem", { name: "Thu hồi thư này" }).click();
  const recalled = page.waitForResponse((r) => /\/recall$/.test(new URL(r.url()).pathname));
  await page.getByRole("dialog").getByRole("button", { name: "Thu hồi" }).click();
  expect((await recalled).status()).toBe(200);
  const report = page.getByRole("dialog", { name: "Báo cáo thu hồi thư" });
  await expect(report.getByText("minh.jensen@bluemail.test")).toBeVisible();
  await expect(report.getByText("Đã thu hồi")).toBeVisible();
  await expectNoHorizontalScroll(page);

  // minh never opened it: it is gone from his mailbox.
  const other = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(other, "minh.jensen@bluemail.test", `/mail/search?q=${encodeURIComponent(`subject:"${subject}"`)}`);
  await expect(other.getByText(/Không có hội thoại nào/)).toBeVisible();
  await other.close();
});
