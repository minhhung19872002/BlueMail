import { expect, test, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag } from "./helpers";

async function openConversation(page: Page, subject: string) {
  await expect(async () => {
    await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"${subject}"`)}`);
    await expect(page.locator(".bm-conv-main", { hasText: subject }).first()).toBeVisible({ timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
  await page.locator(".bm-conv-main", { hasText: subject }).first().click();
}

test("voting buttons: the colleague votes and the sender sees the tally", async ({ page, browser }) => {
  test.skip(isPhone(page), "the options menu is the same on phones; one run is enough for the mail flow");
  const subject = `Bỏ phiếu ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill("minh.jensen@bluemail.test");
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Anh duyệt giúp em ngân sách quý tới.");
  await page.getByRole("button", { name: "Tùy chọn thư" }).click();
  await page.getByRole("menuitem", { name: "Dùng nút bỏ phiếu" }).hover();
  await page.getByRole("menuitem", { name: "Đồng ý; Từ chối" }).click();
  await expect(page.getByText("Đã lưu")).toBeVisible();
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);

  // minh votes "Đồng ý".
  const minh = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(minh, "minh.jensen@bluemail.test");
  await openConversation(minh, subject);
  await expect(minh.getByText("Người gửi đề nghị bạn bỏ phiếu.", { exact: false })).toBeVisible();
  const voted = minh.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname));
  await minh.locator(".bm-vote").getByRole("button", { name: "Đồng ý" }).click();
  expect((await voted).status()).toBe(200);
  await expect(minh.getByText("Đã gửi phiếu “Đồng ý”.")).toBeVisible();
  await expectNoHorizontalScroll(minh);
  await minh.close();

  // hoa sees the tally once the vote has been delivered.
  await expect(async () => {
    await openConversation(page, subject);
    await expect(page.getByRole("region", { name: "Kết quả bỏ phiếu" }).getByText("minh.jensen@bluemail.test")).toBeVisible({ timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [3_000] });
  await expect(page.getByRole("region", { name: "Kết quả bỏ phiếu" }).getByText("1 phiếu")).toBeVisible();
});
