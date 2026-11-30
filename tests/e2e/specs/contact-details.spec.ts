import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, signIn, tag } from "./helpers";

test("contact details as Outlook: birthday, address, web page; the birthday shows on the calendar", async ({ page }) => {
  test.skip(isPhone(page), "the same form on phones; calendar navigation differs");
  const name = `Sinh nhật thử ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/contacts");
  await page.getByRole("button", { name: "Liên hệ mới" }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("textbox", { name: "Tên", exact: true }).fill(name);
  await dialog.getByRole("textbox", { name: "Phòng ban" }).fill("Kế toán");
  await dialog.getByRole("textbox", { name: "Trang web" }).fill("abc.vn");
  const bday = dialog.getByRole("textbox", { name: "Ngày sinh" });
  await bday.click();
  await bday.fill("12/03/1990");
  await bday.press("Enter");
  await dialog.getByRole("button", { name: "Thêm địa chỉ" }).click();
  await dialog.getByRole("textbox", { name: "Địa chỉ", exact: true }).fill("12 Lê Lợi, Quận 1, TP HCM");
  await expectNoHorizontalScroll(page);
  const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/contacts") && r.request().method() === "POST");
  await dialog.getByRole("button", { name: "Lưu" }).click();
  expect((await saved).ok()).toBeTruthy();
  const row = page.locator(".ant-list-item", { hasText: name });
  await expect(row).toContainText("Kế toán");
  await expect(row).toContainText("🎂");

  // On the calendar the birthday is a read-only all-day item that leads back to the contact.
  await page.goto("/calendar");
  const box = page.getByRole("textbox", { name: "Đến ngày" });
  await box.click();
  await box.fill("2027-03-12");
  await box.press("Enter");
  const chip = page.getByRole("button", { name: new RegExp(name) }).first();
  await expect(chip).toBeVisible();
  await chip.click();
  await expect(page.getByRole("button", { name: "Sửa" })).toHaveCount(0);
  await page.screenshot({ path: `out/birthday-${page.viewportSize()?.width}.png` });
  await page.getByRole("button", { name: "Mở liên hệ" }).click();
  await expect(page).toHaveURL(/\/contacts\?q=/);
  await expect(page.locator(".ant-list-item", { hasText: name })).toHaveCount(1);

  // Clean up.
  await page.locator(".ant-list-item", { hasText: name }).getByRole("button", { name: "Xoá" }).click();
  await page.getByRole("dialog").getByRole("button", { name: /OK|Đồng ý/ }).click();
  await expect(page.locator(".ant-list-item", { hasText: name })).toHaveCount(0);
});
