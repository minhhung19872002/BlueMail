import { expect, test } from "@playwright/test";
import { isPhone, openCompose, signIn, tag } from "./helpers";

/** Outlook writes in the reading pane; a window of its own is one click away. */
test("a message is written in the reading pane, and gives way to a message of the list", async ({ page }) => {
  test.skip(isPhone(page), "phones have no reading pane: writing fills the screen");
  await signIn(page, "minh.jensen@bluemail.test");
  const pane = page.locator(".bm-split-reader");
  await expect(pane).toBeVisible();
  await openCompose(page);
  const win = page.locator(".bm-compose-pane");
  await expect(win).toBeVisible();
  const [a, b] = [await win.boundingBox(), await pane.boundingBox()];
  for (const k of ["x", "y", "width", "height"] as const) expect(Math.abs(a![k] - b![k]), k).toBeLessThan(2);
  // Send stands above the text, as in Outlook.
  const send = await win.getByRole("button", { name: "Gửi", exact: true }).boundingBox();
  const subject = win.getByRole("textbox", { name: "Tiêu đề" });
  expect(send!.y).toBeLessThan((await subject.boundingBox())!.y);

  const title = `Khung đọc ${tag()}`;
  await subject.fill(title);
  await page.screenshot({ path: `out/compose-pane-${page.viewportSize()?.width}.png` });
  await page.locator(".bm-conv-main").first().click();
  await expect(page.locator(".bm-thread")).toBeVisible();
  await expect(win).toHaveCount(0);
  const down = page.locator(".bm-compose-min");
  await down.getByRole("button", { name: title }).click();
  await expect(win.getByRole("textbox", { name: "Tiêu đề" })).toHaveValue(title);

  await win.getByRole("button", { name: "Mở ra cửa sổ riêng" }).click();
  await expect(win).toHaveCount(0);
  const own = page.locator(".bm-compose");
  await expect(own.getByRole("textbox", { name: "Tiêu đề" })).toHaveValue(title);
  await own.getByRole("button", { name: "Đưa lại vào khung đọc" }).click();
  await expect(win).toBeVisible();
  await win.getByRole("button", { name: "Huỷ thư nháp" }).click();
  await expect(page.locator(".bm-compose")).toHaveCount(0);
});
