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

/** After sign-in (the routes must not stand in the way to BlueID); the page is reloaded to read them. */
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
  await page.reload();
  await page.waitForURL(/\/mail\//);
}

test("The organisation's apps open from the app switcher in a new tab", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  await withTiles(page, tiles);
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
  // The icon came through BlueMail (a blob of the page); a tile without one shows its initial. On phones the icon is the menu
  // item's (antd stretches the link over the whole item).
  const row = (name: string | RegExp) => isPhone(page) ? list.getByRole("menuitem").filter({ hasText: name }) : list.getByRole("listitem").filter({ hasText: name });
  await expect(row("Chấm công").locator("img.bm-tile-icon")).toHaveAttribute("src", /^blob:/);
  await expect(row(/Sổ tay/).locator(".bm-tile-initial")).toHaveText("S");
  await expect(row(/Sổ tay/).locator(".bm-tile-initial")).toHaveCSS("color", "rgb(255, 255, 255)");
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `test-results/org-apps-${isPhone(page) ? "375" : "1366"}.png` });
});

test("No tiles, or BlueAdmin away: the switcher is as before", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  await withTiles(page, "fail");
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

// The real chain (BM_E2E_BLUEADMIN=1): BlueID dev (contract 1.38) gives the launcher.read token, BlueAdmin dev answers the tiles of
// the tenant; the API runs with BM_BLUEADMIN_URL/BM_BLUEADMIN_RESOURCE (and BM_BLUEADMIN_CA_FILE for BlueAdmin's Caddy root).
test("Real BlueAdmin: every tile of the organisation shows as a link", async ({ page }) => {
  test.skip(!process.env.BM_E2E_BLUEADMIN, "needs BlueAdmin dev with tiles for the tenant (BM_E2E_BLUEADMIN=1)");
  const answer = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/launcher-tiles"));
  await signIn(page, "minh.jensen@bluemail.test");
  const items = (await (await answer).json()).data.items as { name: string; url: string }[];
  expect(items.length, "BlueAdmin gave tiles for the tenant").toBeGreaterThan(0);
  let list;
  if (isPhone(page)) {
    await page.getByRole("button", { name: "Menu chính" }).click();
    list = page.locator(".bm-sider");
  } else {
    await page.getByRole("navigation", { name: "Ứng dụng" }).getByRole("button", { name: "Ứng dụng của tổ chức" }).click();
    list = page.getByRole("list", { name: "Ứng dụng của tổ chức" });
  }
  for (const item of items) await expect(list.getByRole("link", { name: item.name })).toHaveAttribute("href", item.url);
  await expectNoHorizontalScroll(page);
});
