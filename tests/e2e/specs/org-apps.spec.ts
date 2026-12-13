import { expect, test, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, signIn } from "./helpers";

// P-MAIL-18: the organisation's custom app tiles (BlueAdmin contract 2.5) in the app switcher. The dev stack has no BlueAdmin with
// launcher.read yet (BlueID contract 1.38), so the API's two answers are given by the test: the server side has its own tests
// (LauncherTilesTests) against a fake BlueAdmin.

const tiles = [
  { id: "hr", name: "Chấm công", url: "https://hr.example.vn/cham-cong", description: "Giờ vào, giờ ra", hasIcon: true },
  { id: "wiki", name: "Sổ tay nội bộ của công ty có tên rất dài", url: "https://wiki.example.vn/", description: null, hasIcon: false },
];

// A 1x1 PNG: the icon the API hands over in place of BlueAdmin's iconUrl.
const png = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==", "base64");

async function withTiles(page: Page, items: typeof tiles | "fail") {
  await page.route("**/api/v1/me", async (route) => {
    const res = await route.fetch();
    const json = await res.json();
    json.data.launcherTiles = true;
    await route.fulfill({ response: res, json });
  });
  await page.route("**/api/v1/me/launcher-tiles", (route) =>
    items === "fail" ? route.fulfill({ status: 502, json: { code: "x" } }) : route.fulfill({ json: { data: { items } } }));
  await page.route("**/api/v1/me/launcher-tiles/*/icon", (route) => route.fulfill({ body: png, contentType: "image/png" }));
}

test("The organisation's apps open from the app switcher in a new tab", async ({ page }) => {
  await withTiles(page, tiles);
  await signIn(page, "minh.jensen@bluemail.test");
  let list;
  if (isPhone(page)) {
    // Phones have no app rail: the tiles are a group of the main menu, under Calendar, Tasks and People.
    await page.getByRole("button", { name: "Menu chính" }).click();
    list = page.locator(".bm-sider");
    await expect(list.getByText("Ứng dụng của tổ chức")).toBeVisible();
  } else {
    const rail = page.getByRole("navigation", { name: "Ứng dụng" });
    await rail.getByRole("button", { name: "Ứng dụng của tổ chức" }).click();
    list = page.getByRole("list", { name: "Ứng dụng của tổ chức" });
  }
  const hr = list.getByRole("link", { name: "Chấm công" });
  await expect(hr).toBeVisible();
  await expect(hr).toHaveAttribute("href", "https://hr.example.vn/cham-cong");
  await expect(hr).toHaveAttribute("target", "_blank");
  await expect(hr).toHaveAttribute("rel", "noopener noreferrer");
  // The icon came through BlueMail (a blob of the page); a tile without one shows its initial.
  await expect(hr.locator("img.bm-tile-icon")).toHaveAttribute("src", /^blob:/);
  await expect(list.getByRole("link", { name: /Sổ tay/ }).locator(".bm-tile-initial")).toHaveText("S");
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `test-results/org-apps-${isPhone(page) ? "375" : "1366"}.png` });
});

test("No tiles, or BlueAdmin away: the switcher is as before", async ({ page }) => {
  await withTiles(page, "fail");
  await signIn(page, "minh.jensen@bluemail.test");
  if (isPhone(page)) {
    await page.getByRole("button", { name: "Menu chính" }).click();
    await expect(page.locator(".bm-sider").getByRole("menuitem", { name: "Danh bạ" })).toBeVisible();
    await expect(page.getByText("Ứng dụng của tổ chức")).toHaveCount(0);
  } else {
    const rail = page.getByRole("navigation", { name: "Ứng dụng" });
    await expect(rail.getByRole("button", { name: "Danh bạ" })).toBeVisible();
    await expect(rail.getByRole("button", { name: "Ứng dụng của tổ chức" })).toHaveCount(0);
  }
});
