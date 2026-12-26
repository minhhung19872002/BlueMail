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
