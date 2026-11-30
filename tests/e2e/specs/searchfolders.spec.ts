import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, signIn, tag } from "./helpers";

test("Outlook search folders: create from a preset, save a search, delete", async ({ page }) => {
  test.skip(isPhone(page), "the folder pane is a menu on phones; covered on desktop");
  const name = `Chưa đọc ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test");
  const nav = page.locator(".ant-layout-sider");

  // Earlier runs may have left folders behind (at most 20 per user).
  // Delete buttons are hidden until the pointer is on the folder (as for labels).
  const old = nav.locator("li.ant-menu-item").filter({ has: page.locator('.bm-nav-del[aria-label^="Xoá thư mục tìm kiếm Chưa đọc "], .bm-nav-del[aria-label^="Xoá thư mục tìm kiếm from:"]') });
  while (await old.count() > 0) {
    await old.first().hover();
    await old.first().locator(".bm-nav-del").click();
    await page.getByRole("dialog").getByRole("button", { name: "Đồng ý" }).click();
    await expect(page.getByRole("dialog")).toHaveCount(0);
  }

  await nav.getByRole("button", { name: "Thư mục tìm kiếm mới" }).click();
  const dialog = page.getByRole("dialog", { name: "Thư mục tìm kiếm mới" });
  await dialog.getByRole("radio", { name: "Thư chưa đọc", exact: true }).check();
  await dialog.getByRole("textbox", { name: "Tên thư mục" }).fill(name);
  await expect(dialog.getByText("Tìm: is:unread")).toBeVisible();
  await dialog.getByRole("button", { name: "Tạo" }).click();
  await expect(page).toHaveURL(/\/mail\/folder\/[0-9a-f]+/);
  await expect(page.locator("#mailbox-title")).toHaveText(name);
  await expect(nav.getByRole("menuitem", { name: new RegExp(name) })).toBeVisible();
  await expectNoHorizontalScroll(page);

  // A broken query is explained in the dialog, not saved.
  await nav.getByRole("button", { name: "Thư mục tìm kiếm mới" }).click();
  await dialog.getByRole("radio", { name: "Tạo thư mục tìm kiếm tuỳ chỉnh" }).check();
  await dialog.getByRole("textbox", { name: "Tìm kiếm" }).fill("is:nothing");
  await dialog.getByRole("button", { name: "Tạo" }).click();
  await expect(dialog.getByRole("alert")).toBeVisible();
  await dialog.getByRole("button", { name: "Hủy" }).click();

  // Save the search on screen.
  const q = `from:${tag()}@nowhere.test`;
  await page.goto(`/mail/search?q=${encodeURIComponent(q)}`);
  await page.getByRole("button", { name: "Lưu tìm kiếm" }).click();
  await expect(dialog.getByText(`Tìm: ${q}`)).toBeVisible();
  await dialog.getByRole("button", { name: "Tạo" }).click();
  await expect(page.locator("#mailbox-title")).toHaveText(q);

  // Clean up both folders.
  for (const n of [q, name]) {
    await nav.locator("li.ant-menu-item").filter({ hasText: n }).first().hover();
    await nav.getByRole("button", { name: `Xoá thư mục tìm kiếm ${n}` }).click();
    await page.getByRole("dialog").getByRole("button", { name: "Đồng ý" }).click();
    await expect(nav.getByRole("button", { name: `Xoá thư mục tìm kiếm ${n}` })).toHaveCount(0);
  }
});
