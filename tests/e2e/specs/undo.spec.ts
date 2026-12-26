import { expect, test, type Page } from "@playwright/test";
import { isPhone, openCompose, signIn, tag } from "./helpers";

/** Mail to oneself: one conversation in the Inbox of this run. */
async function mailToSelf(page: Page, email: string, subject: string): Promise<void> {
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill(email);
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Thư thử hoàn tác.");
  await expect(page.getByText("Đã lưu")).toBeVisible();
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);
  await expect(async () => {
    await page.goto("/mail/inbox");
    await expect(page.locator(".bm-conv", { hasText: subject })).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
}

const action = (page: Page, name: string) => page.waitForResponse((r) => r.url().includes("/api/v1/mail/actions") && r.request().postDataJSON()?.action === name);

test("Undo as Outlook: the ribbon's button and Ctrl+Z; on a phone, in the notice", async ({ page }) => {
  const subject = `Hoàn tác ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await mailToSelf(page, "minh.jensen@bluemail.test", subject);
  const row = page.locator(".bm-conv", { hasText: subject });
  if (isPhone(page)) {
    await row.locator(".bm-conv-main").click();
    const deleted = action(page, "trash");
    await page.locator(".bm-thread").getByRole("button", { name: "Xoá", exact: true }).click();
    expect((await deleted).ok()).toBeTruthy();
    await expect(row).toHaveCount(0);
    const back = action(page, "untrash");
    await page.locator(".ant-message").getByRole("button", { name: "Hoàn tác" }).click();
    expect((await back).ok()).toBeTruthy();
    await expect(row).toHaveCount(1);
  } else {
    const ribbon = page.getByRole("region", { name: "Thanh lệnh" });
    const undo = ribbon.getByRole("button", { name: "Hoàn tác" });
    await expect(undo).toBeDisabled(); // nothing done yet
    // From the ribbon, on the open conversation.
    await row.locator(".bm-conv-main").click();
    await expect(page.locator("#bm-thread-subject")).toBeVisible();
    const deleted = action(page, "trash");
    await ribbon.getByRole("button", { name: "Xoá", exact: true }).click();
    expect((await deleted).ok()).toBeTruthy();
    await expect(row).toHaveCount(0);
    const back = action(page, "untrash");
    await undo.click();
    expect((await back).ok()).toBeTruthy();
    await expect(row).toHaveCount(1);
    await expect(undo).toBeDisabled(); // once
    // Dragged onto Starred: a star, and it stays in the Inbox (BUG-1023). Onto Trash: deleted, said so (BUG-1019), and taken back.
    const folder = (name: string) => page.getByRole("navigation", { name: "Nhãn" }).locator(".bm-nav-item", { hasText: name });
    const starred = action(page, "star");
    await row.dragTo(folder("Có gắn dấu sao"));
    expect((await starred).ok()).toBeTruthy();
    await expect(page.locator(".ant-message").getByText(/^Đã gắn dấu sao/)).toBeVisible();
    await expect(row).toHaveCount(1);
    const binned = action(page, "trash");
    await row.dragTo(folder("Thùng rác"));
    expect((await binned).ok()).toBeTruthy();
    await expect(page.locator(".ant-message").getByText(/Thùng rác/).last()).toBeVisible();
    await expect(row).toHaveCount(0);
    const returned = action(page, "untrash");
    await undo.click();
    expect((await returned).ok()).toBeTruthy();
    await expect(row).toHaveCount(1);
    // With Ctrl+Z, on the row's own button; the one-letter shortcuts are off.
    await row.hover();
    const archived = action(page, "archive");
    await row.getByRole("button", { name: "Lưu trữ" }).click();
    expect((await archived).ok()).toBeTruthy();
    await expect(row).toHaveCount(0);
    const again = action(page, "moveToInbox");
    await page.keyboard.press("Control+z");
    expect((await again).ok()).toBeTruthy();
    await expect(row).toHaveCount(1);
  }
  // Clean-up.
  await row.getByRole("checkbox").check();
  await page.getByRole("toolbar", { name: "Thao tác với hội thoại" }).or(page.getByRole("region", { name: "Thanh lệnh" })).getByRole("button", { name: "Xoá", exact: true }).first().click();
  await expect(row).toHaveCount(0);
});
