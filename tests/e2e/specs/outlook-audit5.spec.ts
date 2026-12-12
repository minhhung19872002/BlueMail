import { expect, test, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, signIn } from "./helpers";

// docs/11 audit, batch 5: rows whose features had older tests that did not cover every part the row claims
// (the ribbon in both modes with folder icons, a window-fitting page, sorting by size and subject).

/** The element's computed overflow-y and whether its content is taller than the box. */
async function scrollState(page: Page, selector: string) {
  return page.locator(selector).first().evaluate((el) => ({
    overflowY: getComputedStyle(el).overflowY, scrolls: el.scrollHeight > el.clientHeight + 1, height: el.clientHeight,
  }));
}

test("Ribbon: File, Home, View and Help tabs, classic and simplified; folder pane with icons", async ({ page }) => {
  test.skip(isPhone(page), "phones keep the compact command bar instead of the ribbon (docs/11 row: desktop only)");
  await signIn(page, "minh.jensen@bluemail.test");
  const ribbon = page.getByRole("region", { name: "Thanh lệnh" });
  for (const name of ["Tệp", "Trang chủ", "Xem", "Trợ giúp"]) await expect(ribbon.getByRole("tab", { name })).toBeVisible();
  // Classic: commands in named groups with their labels.
  await expect(ribbon.getByRole("group", { name: "Phản hồi" })).toBeVisible();
  await expect(ribbon.getByRole("button", { name: "Thư mới" })).toBeVisible();
  const classicHeight = (await ribbon.boundingBox())!.height;
  // Simplified (the toggle at the ribbon's end): one line, same commands; the choice is kept after a reload.
  await ribbon.getByRole("button", { name: "Thanh lệnh gọn" }).click();
  await expect(ribbon).toHaveClass(/bm-ribbon-simplified/);
  await expect(ribbon.getByRole("button", { name: "Thư mới" })).toBeVisible();
  expect((await ribbon.boundingBox())!.height).toBeLessThan(classicHeight);
  await page.reload();
  await expect(page.getByRole("region", { name: "Thanh lệnh" })).toHaveClass(/bm-ribbon-simplified/);
  // Back to classic from View › Layout › Ribbon (Outlook's ribbon menu).
  await page.getByRole("region", { name: "Thanh lệnh" }).getByRole("tab", { name: "Xem" }).click();
  await page.getByRole("region", { name: "Thanh lệnh" }).getByRole("button", { name: "Thanh lệnh", exact: true }).click();
  await page.getByRole("menuitem", { name: "Thanh lệnh đầy đủ" }).click();
  await expect(page.getByRole("region", { name: "Thanh lệnh" })).toHaveClass(/bm-ribbon-classic/);
  // The folder pane: every system folder has its icon.
  const sider = page.locator(".bm-sider");
  for (const name of ["Hộp thư đến", "Đã gửi", "Thư nháp", "Thùng rác"]) {
    const item = sider.getByRole("menuitem").filter({ hasText: name }).first();
    await expect(item).toBeVisible();
    await expect(item.locator(".anticon").first()).toBeVisible();
  }
  await expectNoHorizontalScroll(page);
});

test("The page fits the window: folder pane, message list and reading pane scroll on their own", async ({ page }) => {
  test.skip(isPhone(page), "on phones the page scrolls as one column (docs/11 row: desktop)");
  await signIn(page, "minh.jensen@bluemail.test", "/mail/all");
  await expect(page.locator(".bm-conv").first()).toBeVisible();
  // The document never scrolls, also with a long list.
  const doc = await page.evaluate(() => ({ scroll: document.scrollingElement!.scrollHeight, view: innerHeight }));
  expect(doc.scroll).toBeLessThanOrEqual(doc.view);
  // The list is its own scroll box inside the window; scrolling it leaves the ribbon and the folder pane in place.
  const list = await scrollState(page, ".bm-split-list");
  expect(["auto", "scroll"]).toContain(list.overflowY);
  expect(list.height).toBeLessThan(doc.view);
  const ribbonTop = (await page.getByRole("region", { name: "Thanh lệnh" }).boundingBox())!.y;
  await page.locator(".bm-split-list").first().hover();
  await page.mouse.wheel(0, 2000);
  expect((await page.getByRole("region", { name: "Thanh lệnh" }).boundingBox())!.y).toBe(ribbonTop);
  expect(await page.evaluate(() => document.scrollingElement!.scrollTop)).toBe(0);
  const folders = await scrollState(page, ".bm-sider > .ant-layout-sider-children");
  expect(["auto", "scroll"]).toContain(folders.overflowY);
  // The reading pane scrolls separately too.
  await page.locator(".bm-conv").first().click();
  await expect(page.locator(".bm-split-reader")).toBeVisible();
  expect(["auto", "scroll"]).toContain((await scrollState(page, ".bm-split-reader")).overflowY);
});

test("Sort by size and by subject; the order is kept in the URL", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test", "/mail/all");
  for (const [label, sort, param] of [
    ["Kích thước (lớn nhất trên cùng)", "sort=size", "s=size-desc"],
    ["Tiêu đề (A đến Z)", "sort=subject", "s=subject-asc"],
  ] as const) {
    await page.getByRole("button", { name: /^Sắp xếp:/ }).click();
    const answer = page.waitForResponse((r) => r.url().includes("/api/v1/mail/conversations") && r.url().includes(sort));
    await page.getByRole("menuitem", { name: label }).click();
    const body = (await (await answer).json()) as { data: { items: { subject: string; size?: number }[]; sortFallback?: boolean } };
    await expect(page).toHaveURL(new RegExp(`[?&]${param}`));
    await expect(page.getByRole("button", { name: `Sắp xếp: ${label}` })).toBeVisible();
    // The rows on screen follow the server's order.
    const first = body.data.items[0]?.subject;
    if (first) await expect(page.locator(".bm-conv").first()).toContainText(first);
  }
  await expectNoHorizontalScroll(page);
  // Back to the default order.
  await page.getByRole("button", { name: /^Sắp xếp:/ }).click();
  await page.getByRole("menuitem", { name: "Ngày (mới nhất trên cùng)" }).click();
  await expect(page).not.toHaveURL(/[?&]s=subject/);
});
