import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, signIn, tag } from "./helpers";

test("a weekly task: completing it brings the next one a week later", async ({ page }) => {
  const title = `Báo cáo tuần ${tag()}`;
  await signIn(page, "hoa@bluemail.test", "/tasks");
  const box = page.getByRole("textbox", { name: "Thêm việc" });
  await box.fill(title);
  await box.press("Enter");
  await page.getByText(title).click();

  const drawer = page.getByRole("dialog", { name: "Việc" });
  // A repeat needs a due date: the form says so first.
  await drawer.getByRole("combobox", { name: "Lặp lại" }).click();
  await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Hằng tuần" }).click();
  await drawer.getByRole("button", { name: "Lưu" }).click();
  await expect(drawer.getByText("Hãy chọn ngày hạn cho việc lặp lại.")).toBeVisible();
  await drawer.getByRole("textbox", { name: "Hạn" }).fill("2026-12-04");
  await drawer.getByRole("textbox", { name: "Hạn" }).press("Enter");
  const saved = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PUT");
  await drawer.getByRole("button", { name: "Lưu" }).click();
  expect((await saved).ok()).toBeTruthy();
  await expect(page.locator("li", { hasText: title }).getByText("Hằng tuần")).toBeVisible();
  await expectNoHorizontalScroll(page);

  const done = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PUT");
  await page.getByRole("checkbox", { name: `Hoàn thành: ${title}` }).click();
  expect((await done).ok()).toBeTruthy();
  // The next occurrence is open, due a week later.
  const next = page.locator("li", { hasText: title });
  await expect(next).toHaveCount(1);
  await expect(next.getByText("Hằng tuần")).toBeVisible();
  await expect(next.getByText(/11/)).toBeVisible();

  // Leave the list as it was: delete the next occurrence.
  await page.getByText(title).click();
  await drawer.getByRole("button", { name: "Xoá việc" }).click();
  const removed = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "DELETE");
  await page.getByRole("dialog").getByRole("button", { name: /OK|Đồng ý/ }).last().click();
  expect((await removed).ok()).toBeTruthy();
  await expect(page.locator("li", { hasText: title })).toHaveCount(0);
});
