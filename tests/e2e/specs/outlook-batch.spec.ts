import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag } from "./helpers";

// Outlook parity added without a browser at hand (vite was stopped): these check the screens of those features.

test("superscript, subscript and the format painter in the compose toolbar", async ({ page }) => {
  test.skip(isPhone(page), "same toolbar on phones");
  await signIn(page, "emma.smith@bluemail.test");
  await openCompose(page);
  const body = page.locator(".ProseMirror").first();
  await body.fill("m2 H2O");
  // The draft is saved as soon as there is text; select after that so the save does not take the selection away.
  await expect(page.getByText("Đã lưu")).toBeVisible();
  const toolbar = page.getByRole("toolbar", { name: "Định dạng" });
  await body.click();
  await body.press("Home");
  await body.press("ArrowRight");
  await body.press("Shift+ArrowRight");
  await toolbar.getByRole("button", { name: /^Chỉ số trên/ }).click();
  await expect(body.locator("sup")).toHaveText("2");
  await toolbar.getByRole("button", { name: /^Chỉ số dưới/ }).click();
  await expect(body.locator("sub")).toHaveText("2");
  await expect(body.locator("sup")).toHaveCount(0);

  // Format painter: bold at the start, painted onto "H2O".
  await body.press("Home");
  await body.press("Shift+ArrowRight");
  await toolbar.getByRole("button", { name: "Đậm" }).click();
  await body.press("Home");
  await toolbar.getByRole("button", { name: "Sao chép định dạng" }).click();
  await body.locator("text=H2O").selectText();
  await body.dispatchEvent("mouseup");
  await expect(body.locator("strong", { hasText: "H2O" })).toHaveCount(1);
  await page.screenshot({ path: `out/format-painter-${page.viewportSize()?.width}.png` });
  await page.getByRole("button", { name: "Huỷ thư nháp" }).click();
});

test("message options: sensitivity, expiry, flag for recipients, plain text", async ({ page }) => {
  test.skip(isPhone(page), "same menu on phones");
  await signIn(page, "emma.smith@bluemail.test");
  await openCompose(page);
  // The options menu allows several choices and stays open after one: open it only when it is closed.
  const options = async () => {
    if (!(await page.getByRole("menuitem", { name: "Mức quan trọng cao" }).isVisible())) await page.getByRole("button", { name: "Tùy chọn thư" }).click();
  };
  await options();
  await page.getByRole("menuitem", { name: "Mức độ nhạy cảm" }).hover();
  const saved = page.waitForResponse((r) => r.url().includes("/api/v1/mail/drafts") && ["POST", "PUT"].includes(r.request().method()));
  await page.getByRole("menuitem", { name: "Mật" }).click();
  expect((await saved).ok()).toBeTruthy();
  await options();
  await page.getByRole("menuitem", { name: "Gắn cờ cho người nhận" }).hover();
  await page.getByRole("menuitem", { name: "Ngày mai" }).click();
  await options();
  await page.getByRole("menuitem", { name: /^Văn bản thuần/ }).click();
  await options();
  await expect(page.getByRole("menuitem", { name: /^Văn bản thuần/ })).toHaveClass(/selected/);
  await page.screenshot({ path: `out/message-options-${page.viewportSize()?.width}.png` });
  await page.keyboard.press("Escape");
  await page.getByRole("button", { name: "Huỷ thư nháp" }).click();
});

test("attach a message from the mailbox", async ({ page }) => {
  test.skip(isPhone(page), "same dialog on phones");
  await signIn(page, "emma.smith@bluemail.test");
  await openCompose(page);
  await page.getByRole("button", { name: "Đính kèm thư" }).click();
  const dialog = page.getByRole("dialog", { name: "Đính kèm thư" });
  await expect(dialog).toBeVisible();
  const first = dialog.getByRole("button", { name: /^Đính kèm “/ }).first();
  await first.click();
  await expect(page.locator(".bm-compose-atts .ant-tag").filter({ hasText: ".eml" })).toHaveCount(1);
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `out/attach-item-${page.viewportSize()?.width}.png` });
  await page.getByRole("button", { name: "Huỷ thư nháp" }).click();
});

test("junk options: safe recipients, blocked top-level domains and encodings", async ({ page }) => {
  test.skip(isPhone(page), "same settings on phones");
  await signIn(page, "emma.smith@bluemail.test", "/settings/filters?tab=blocked");
  const putSettings = () => page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  // Leftovers of earlier runs (test domains start with "zz") go first, once the settings are loaded.
  await expect(page.getByRole("combobox", { name: "Tên miền cấp cao nhất bị chặn" })).toBeVisible();
  const stale = page.locator(".ant-select-selection-item", { hasText: /^zz/ });
  while ((await stale.count()) > 0) {
    const saved = putSettings();
    await stale.first().locator(".ant-select-selection-item-remove").click();
    await saved;
  }
  const tld = page.getByRole("combobox", { name: "Tên miền cấp cao nhất bị chặn" });
  const name = "zz" + tag().slice(0, 3);
  let saved = putSettings();
  await tld.fill(name);
  await tld.press("Enter");
  expect((await saved).ok()).toBeTruthy();
  await page.keyboard.press("Escape");

  // Controlled by the saved settings: click, wait for the save, then look.
  const cyrillic = page.getByRole("checkbox", { name: "Kirin (Nga…)" });
  const was = await cyrillic.isChecked();
  saved = putSettings();
  await cyrillic.click();
  expect((await saved).ok()).toBeTruthy();
  await expect(cyrillic).toBeChecked({ checked: !was });
  await page.screenshot({ path: `out/junk-international-${page.viewportSize()?.width}.png` });

  // Put things back.
  saved = putSettings();
  await cyrillic.click();
  await saved;
  if (was !== (await cyrillic.isChecked())) throw new Error("the encoding was not restored");
  saved = putSettings();
  await page.locator(".ant-select-selection-item", { hasText: name }).locator(".ant-select-selection-item-remove").click();
  await saved;

  await page.getByRole("tab", { name: "Người gửi an toàn" }).click();
  await expect(page.getByRole("combobox", { name: "Người nhận an toàn" })).toBeVisible();
  await expectNoHorizontalScroll(page);
});

test("empty Trash asks first", async ({ page }) => {
  test.skip(isPhone(page), "same list on phones");
  await signIn(page, "emma.smith@bluemail.test", "/mail/trash");
  const empty = page.getByRole("button", { name: "Làm trống thư mục" });
  test.skip((await empty.count()) === 0, "Trash is empty");
  await empty.click();
  await expect(page.getByRole("dialog", { name: "Làm trống Thùng rác?" })).toBeVisible();
  await page.screenshot({ path: `out/empty-trash-${page.viewportSize()?.width}.png` });
  await page.getByRole("button", { name: "Hủy" }).click();
});

test("task details: start date, status and percent complete", async ({ page }) => {
  const title = `Trạng thái ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/tasks");
  const box = page.getByRole("textbox", { name: "Thêm việc" });
  await box.fill(title);
  await box.press("Enter");
  await page.getByText(title).click();
  const drawer = page.getByRole("dialog", { name: "Việc" });
  // Wait for the drawer to finish sliding in.
  await expect(drawer).toBeInViewport({ ratio: 0.99 });
  await drawer.getByRole("combobox", { name: "Trạng thái" }).click({ force: true });
  await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Đang làm" }).click();
  await drawer.getByRole("spinbutton", { name: "% hoàn thành" }).fill("50");
  const saved = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PATCH");
  await drawer.getByRole("button", { name: "Lưu" }).click();
  expect((await saved).ok()).toBeTruthy();
  await expect(page.locator("li", { hasText: title }).getByText("Đang làm · 50%")).toBeVisible();
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `out/task-status-${page.viewportSize()?.width}.png` });
});

test("contact favorites", async ({ page }) => {
  test.skip(isPhone(page), "same list on phones");
  await signIn(page, "emma.smith@bluemail.test", "/contacts");
  const star = page.getByRole("button", { name: /^Thêm .+ vào yêu thích$/ }).first();
  test.skip((await star.count()) === 0, "no saved contacts");
  const name = ((await star.getAttribute("aria-label")) ?? "").replace(/^Thêm /, "").replace(/ vào yêu thích$/, "");
  await star.click();
  await page.getByRole("tab", { name: "Yêu thích" }).click();
  const favorites = page.getByRole("tabpanel", { name: "Yêu thích" });
  await expect(favorites.locator(".ant-list-item", { hasText: name })).toBeVisible();
  await page.screenshot({ path: `out/contact-favorites-${page.viewportSize()?.width}.png` });
  const removed = page.waitForResponse((r) => r.url().endsWith("/favorite") && r.request().method() === "PUT");
  await favorites.getByRole("button", { name: `Bỏ ${name} khỏi yêu thích` }).click();
  expect((await removed).ok()).toBeTruthy();
  await expect(favorites.locator(".ant-list-item", { hasText: name })).toHaveCount(0);
});

test("calendar options: holidays, week numbers; Tết shows on the calendar", async ({ page }) => {
  test.skip(isPhone(page), "same settings on phones; calendar navigation differs");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  const holidays = page.getByRole("combobox", { name: "Ngày lễ trên lịch" });
  await holidays.click({ force: true });
  await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Việt Nam" }).click();
  const weeks = page.getByRole("switch", { name: "Hiện số tuần" });
  if (!(await weeks.isChecked())) await weeks.click();
  try {
    await page.goto("/calendar");
    const box = page.getByRole("textbox", { name: "Đến ngày" });
    await box.click();
    await box.fill("2027-02-06");
    await box.press("Enter");
    await expect(page.getByText(/^Tuần \d+/)).toBeVisible();
    await expect(page.getByRole("button", { name: /Tết Nguyên đán \(mùng 1\)/ }).first()).toBeVisible();
    await page.screenshot({ path: `out/holidays-${page.viewportSize()?.width}.png` });
  } finally {
    await page.goto("/settings");
    await page.getByRole("combobox", { name: "Ngày lễ trên lịch" }).click({ force: true });
    await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Không hiện" }).click();
    await page.getByRole("switch", { name: "Hiện số tuần" }).click();
  }
});

test("automatic replies: outside message and block my calendar", async ({ page }) => {
  test.skip(isPhone(page), "same form on phones");
  await signIn(page, "emma.smith@bluemail.test", "/settings/vacation");
  await page.getByRole("checkbox", { name: "Gửi thư trả lời khác cho người ngoài tổ chức" }).check();
  await expect(page.getByRole("textbox", { name: "Thư trả lời cho người ngoài tổ chức" })).toBeVisible();
  await expect(page.getByRole("checkbox", { name: /Chặn lịch của tôi/ })).toBeVisible();
  await expect(page.getByRole("checkbox", { name: /Từ chối lời mời họp mới/ })).toBeVisible();
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `out/automatic-replies-${page.viewportSize()?.width}.png` });
});
