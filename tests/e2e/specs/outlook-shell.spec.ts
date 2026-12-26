import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, signIn } from "./helpers";

test("Calendar, People and To Do have no mail folders beside them, as Outlook; phones reach them from the menu", async ({ page }) => {
  await signIn(page, "emma.smith@bluemail.test");
  const folders = page.getByRole("navigation", { name: "Nhãn" });
  const menu = page.getByRole("button", { name: "Menu chính" });
  if (!isPhone(page)) await expect(folders).toBeVisible();
  for (const path of ["/calendar", "/contacts", "/tasks"]) {
    await page.goto(path);
    await expect(page.locator("main")).toBeVisible();
    if (isPhone(page)) {
      await menu.click();
      await expect(folders).toBeInViewport();
      await menu.click();
    } else {
      await expect(folders).toHaveCount(0);
      await expect(menu).toHaveCount(0); // it had nothing to open (BUG-1015)
    }
    await expectNoHorizontalScroll(page);
  }
});

test("Reply stays where it is while the text of the message loads (BUG-1020)", async ({ page }) => {
  await signIn(page, "emma.smith@bluemail.test");
  await page.goto("/mail/inbox");
  let release = () => {};
  const held = new Promise<void>((r) => { release = r; });
  await page.route(/\/mail\/messages\/[^/]+\/body/, async (route) => { await held; await route.continue(); });
  await page.locator(".bm-conv-main").first().click();
  const reply = page.locator(".bm-reply-bar").last();
  await expect(reply).toBeAttached();
  const top = () => reply.evaluate((e) => Math.round(e.getBoundingClientRect().top + (e.closest(".bm-thread")?.scrollTop ?? 0)));
  const before = await top();
  release();
  await expect(page.locator("iframe.bm-msg-frame").last()).toBeAttached();
  expect(Math.abs((await top()) - before)).toBeLessThanOrEqual(8);
});

test("The headings of the folder pane fold as in Outlook and stay so; none of them leaves the page (BUG-1021)", async ({ page }) => {
  await signIn(page, "emma.smith@bluemail.test");
  await page.goto("/mail/inbox");
  if (isPhone(page)) await page.getByRole("button", { name: "Menu chính" }).click();
  const folders = page.getByRole("navigation", { name: "Nhãn" });
  const heading = folders.getByRole("button", { name: "Yêu thích", exact: true });
  const inbox = folders.getByRole("menuitem", { name: /Hộp thư đến/ });
  await expect(inbox).toHaveCount(2); // in Favorites and in the list of folders
  await heading.click();
  await expect(heading).toHaveAttribute("aria-expanded", "false");
  await expect(inbox).toHaveCount(1);
  const saved = folders.getByRole("button", { name: "Thư mục tìm kiếm", exact: true });
  await saved.scrollIntoViewIfNeeded();
  await saved.click();
  await expect(saved).toHaveAttribute("aria-expanded", "false");
  expect(new URL(page.url()).pathname).toBe("/mail/inbox");
  await page.reload();
  if (isPhone(page)) await page.getByRole("button", { name: "Menu chính" }).click();
  await expect(heading).toHaveAttribute("aria-expanded", "false");
  await heading.click();
  await expect(inbox).toHaveCount(2);
  await expectNoHorizontalScroll(page);
});

test("The answers stand at the head of a message, as Outlook: no scrolling for a short one", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  await page.locator(".bm-conv-main").first().click();
  const quick = page.locator(".bm-msg-quick").last();
  await expect(quick.getByRole("button")).toHaveCount(3);
  await expectNoHorizontalScroll(page);
  await quick.getByRole("button", { name: "Trả lời", exact: true }).click();
  const win = page.locator(isPhone(page) ? ".bm-compose" : ".bm-compose-pane");
  await expect(win.getByRole("textbox", { name: "Tiêu đề" })).toHaveValue(/^(Re|Trả lời):/i);
  await win.getByRole("button", { name: "Huỷ thư nháp" }).click();
  await expect(page.locator(".bm-compose")).toHaveCount(0);
});
