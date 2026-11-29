import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag } from "./helpers";

test("Outlook formatting: highlight, emoji and a table with an added row survive sending", async ({ page }) => {
  test.skip(isPhone(page), "the same toolbar wraps on phones; checked for horizontal scrolling in mail.spec");
  const subject = `Định dạng ${tag()}`;
  await signIn(page, "hoa@bluemail.test");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill("hoa@bluemail.test");
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  const body = page.locator(".ProseMirror").first();
  await body.fill("Kế hoạch");
  const toolbar = page.getByRole("toolbar", { name: "Định dạng" });
  await toolbar.getByRole("button", { name: "Kiểu" }).click();
  await page.getByRole("menuitem", { name: "Tiêu đề 2" }).click();
  await expect(body.locator("h2")).toHaveText("Kế hoạch");
  await body.press("End");
  await body.press("Enter");
  await body.pressSequentially("Hạn chót thứ Sáu");
  await body.press("Shift+Home");

  await toolbar.getByRole("button", { name: "Tô sáng" }).click();
  await page.getByRole("radiogroup", { name: "Tô sáng" }).getByRole("button").nth(1).click();
  await body.press("End");
  await toolbar.getByRole("button", { name: "Biểu tượng cảm xúc" }).click();
  await page.getByRole("group", { name: "Biểu tượng cảm xúc" }).getByRole("button", { name: "🎉" }).click();
  await body.press("End");
  await body.press("Enter");
  await toolbar.getByRole("button", { name: "Bảng" }).click();
  await toolbar.getByRole("button", { name: "Bảng" }).click(); // now the table tools
  await page.getByRole("menuitem", { name: "Chèn hàng phía dưới" }).click();
  await expect(body.locator("table tr")).toHaveCount(4);
  await expectNoHorizontalScroll(page);

  // Undo the added row, redo it.
  await toolbar.getByRole("button", { name: /^Bỏ bước vừa gõ/ }).click();
  await expect(body.locator("table tr")).toHaveCount(3);
  await toolbar.getByRole("button", { name: /^Làm lại/ }).click();
  await expect(body.locator("table tr")).toHaveCount(4);

  await expect(page.getByText("Đã lưu")).toBeVisible();
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);

  await expect(async () => {
    await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"${subject}"`)}`);
    await expect(page.locator(".bm-conv-main", { hasText: subject })).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
  await page.locator(".bm-conv-main", { hasText: subject }).click();
  const frame = page.frameLocator(".bm-msg-frame").last();
  await expect(frame.locator("[style*='background-color']", { hasText: "Hạn chót" })).toHaveCount(1);
  await expect(frame.getByText("🎉")).toBeVisible();
  await expect(frame.locator("h2")).toHaveText("Kế hoạch");
  await expect(frame.locator("table tr")).toHaveCount(4);
});
