import { execFileSync } from "node:child_process";
import { expect, test, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag } from "./helpers";

// Second batch of Outlook parity screens made while vite was stopped.

test("storage page: space per folder, largest messages, delete older", async ({ page }) => {
  await signIn(page, "emma.smith@bluemail.test", "/settings/storage");
  await expect(page.getByRole("heading", { name: "Dung lượng", exact: true })).toBeVisible();
  await expect(page.getByRole("columnheader", { name: "Thư mục" })).toBeVisible();
  await expect(page.getByText("Thư lớn nhất")).toBeVisible();
  // Inbox tabs are named, not shown by their system key.
  await expect(page.getByRole("cell", { name: /^CATEGORY_/ })).toHaveCount(0);
  const clean = page.getByRole("button", { name: /^Xoá thư cũ trong / }).first();
  await clean.click();
  await page.getByRole("menuitem", { name: "2 năm" }).click();
  await expect(page.locator(".ant-modal-confirm-title")).toHaveText(/^Xoá thư cũ trong .+\?$/);
  await page.getByRole("button", { name: "Hủy" }).click();
  await expect(page.locator(".ant-modal-confirm")).toHaveCount(0);
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `out/storage-${page.viewportSize()?.width}.png` });
});

test("read in plain text, with 'show as HTML' for one message", async ({ page }) => {
  test.skip(isPhone(page), "same reading pane on phones");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  const toggle = page.getByRole("switch", { name: "Đọc mọi thư ở dạng văn bản thuần" });
  if (!(await toggle.isChecked())) {
    const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
    await toggle.click();
    await saved;
  }
  try {
    await page.goto("/mail/inbox");
    await page.locator(".bm-conv-main").first().click();
    const note = page.getByText("Thư này đã được chuyển sang văn bản thuần.").first();
    if (await note.isVisible({ timeout: 5_000 }).catch(() => false)) {
      await page.screenshot({ path: `out/plain-read-${page.viewportSize()?.width}.png` });
      await page.getByRole("button", { name: "Hiện dạng HTML" }).first().click();
      await expect(note).toHaveCount(0);
    }
  } finally {
    await page.goto("/settings");
    const off = page.getByRole("switch", { name: "Đọc mọi thư ở dạng văn bản thuần" });
    const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
    await off.click();
    await saved;
    await expect(off).not.toBeChecked();
  }
});

/**
 * Deletes the "Giao ban <tag>" events (whole series and separate occurrences) through the API. Clicking them away on the
 * calendar missed some (event chips carry no aria-label), and a daily series left behind reminds every day: its notice
 * covered dialogs of later tests (BUG-127).
 */
async function deleteTestSeries(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const day = 86_400_000;
    const from = new Date(Date.now() - 60 * day).toISOString();
    const to = new Date(Date.now() + 60 * day).toISOString();
    const r = await fetch(`/api/v1/calendar/events?from=${encodeURIComponent(from)}&to=${encodeURIComponent(to)}`);
    const events = ((await r.json()) as { data: { id: string; summary: string }[] }).data;
    const ids = new Set(events.filter((e) => /^Giao ban [a-z0-9]{1,6}( \(riêng\))?$/.test(e.summary)).map((e) => e.id));
    for (const id of ids) {
      const d = await fetch(`/api/v1/calendar/events/${id}`, { method: "DELETE", headers: { "X-BlueMail-Csrf": "1" } });
      if (!d.ok && d.status !== 404) throw new Error(`DELETE ${id}: ${d.status}`);
    }
  });
}

test("calendar: duplicate an event and change one occurrence of a series", async ({ page }) => {
  test.skip(isPhone(page), "calendar navigation differs on phones");
  const title = `Giao ban ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/calendar");
  await deleteTestSeries(page); // leftovers of failed runs
  await page.getByRole("button", { name: "Sự kiện mới" }).click();
  const editor = page.getByRole("dialog", { name: "Sự kiện mới" });
  await editor.getByRole("textbox", { name: "Tiêu đề" }).fill(title);
  // The dialog may still be opening: retry until the options show.
  const daily = page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Hằng ngày" });
  await expect(async () => {
    if (!(await daily.isVisible())) await editor.getByRole("combobox", { name: "Lặp lại" }).click({ force: true });
    await expect(daily).toBeVisible({ timeout: 1_000 });
  }).toPass({ timeout: 15_000 });
  await daily.click(); // waits until the menu stands still: a forced click could miss it
  await expect(editor.locator(".ant-select", { hasText: "Hằng ngày" })).toBeVisible();
  const created = page.waitForResponse((r) => r.url().endsWith("/api/v1/calendar/events") && r.request().method() === "POST");
  await editor.getByRole("button", { name: "Lưu" }).click();
  expect((await created).ok()).toBeTruthy();

  // Open one occurrence: "Only this one" saves a separate event.
  await page.getByRole("button", { name: new RegExp(title) }).first().click();
  await page.getByRole("button", { name: "Sửa" }).click();
  await page.getByRole("button", { name: "Chỉ lần này" }).click();
  const one = page.getByRole("dialog", { name: "Sửa sự kiện" });
  await expect(one.getByRole("combobox", { name: "Lặp lại" })).toBeHidden();
  await one.getByRole("textbox", { name: "Tiêu đề" }).fill(title + " (riêng)");
  const split = page.waitForResponse((r) => r.url().includes("occurrence=") && r.request().method() === "PUT");
  await one.getByRole("button", { name: "Lưu" }).click();
  expect((await split).ok()).toBeTruthy();
  await expect(page.getByRole("button", { name: new RegExp(`${title} \\(riêng\\)`) }).first()).toBeVisible();

  // Duplicate opens a new event with the same title.
  await page.getByRole("button", { name: new RegExp(`${title} \\(riêng\\)`) }).first().click();
  await page.getByRole("button", { name: "Nhân bản" }).click();
  const copy = page.getByRole("dialog", { name: "Sự kiện mới" });
  await expect(copy.getByRole("textbox", { name: "Tiêu đề" })).toHaveValue(title + " (riêng)");
  await page.screenshot({ path: `out/duplicate-event-${page.viewportSize()?.width}.png` });
  await copy.getByRole("button", { name: "Hủy" }).click();
  await expect(copy).toBeHidden();

  await deleteTestSeries(page);

});

test("compose: save the sent copy in a label, horizontal line", async ({ page }) => {
  test.skip(isPhone(page), "same compose window on phones");
  await signIn(page, "emma.smith@bluemail.test");
  await openCompose(page);
  const toolbar = page.getByRole("toolbar", { name: "Định dạng" });
  const body = page.locator(".ProseMirror").first();
  await body.fill("Đoạn một");
  await toolbar.getByRole("button", { name: "Đường kẻ ngang" }).click();
  await expect(body.locator("hr")).toHaveCount(1);
  await page.getByRole("button", { name: "Tùy chọn thư" }).click();
  const sentTo = page.getByRole("menuitem", { name: "Lưu bản đã gửi vào" });
  if (await sentTo.isVisible()) {
    await sentTo.hover();
    await expect(page.getByRole("menuitem", { name: "Chỉ Đã gửi" })).toBeVisible();
  }
  await page.screenshot({ path: `out/save-sent-to-${page.viewportSize()?.width}.png` });
  await page.keyboard.press("Escape");
  await page.getByRole("button", { name: "Huỷ thư nháp" }).click();
});

test("calendar: Vietnamese lunar dates (Outlook global calendar)", async ({ page }) => {
  test.skip(isPhone(page), "same calendar on phones");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  const lunar = page.getByRole("switch", { name: "Hiện ngày âm lịch" });
  const putSettings = () => page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  if (!(await lunar.isChecked())) {
    const saved = putSettings();
    await lunar.click();
    await saved;
  }
  try {
    await page.goto("/calendar");
    await page.getByText("Tháng", { exact: true }).click();
    const box = page.getByRole("textbox", { name: "Đến ngày" });
    await box.click();
    await box.fill("2027-02-06");
    await box.press("Enter");
    await page.keyboard.press("Escape");
    // Tết 2027 is 6 February: the cell says 1/1; month 12 began on 8 January (new moon at 03:24 UTC+7), so the eve is its 29th.
    const tet = page.locator(".bm-cal-cell", { has: page.getByRole("button", { name: "2027-02-06" }) });
    await expect(tet.locator(".bm-cal-lunar")).toHaveText("1/1");
    const eve = page.locator(".bm-cal-cell", { has: page.getByRole("button", { name: "2027-02-05" }) });
    await expect(eve.locator(".bm-cal-lunar")).toHaveText("29");
    await expectNoHorizontalScroll(page);
    await expect(page.locator(".ant-picker-dropdown:visible")).toHaveCount(0);
    await page.screenshot({ path: `out/lunar-month-${page.viewportSize()?.width}.png` });
  } finally {
    await page.goto("/settings");
    const off = page.getByRole("switch", { name: "Hiện ngày âm lịch" });
    const saved = putSettings();
    await off.click();
    await saved;
    await expect(off).not.toBeChecked();
  }
});

test("calendar: conditional formatting colours matching events", async ({ page }) => {
  test.skip(isPhone(page), "same calendar on phones");
  const mark = tag();
  const title = `Khách hàng ${mark}`;
  const putSettings = () => page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  const formatting = page.getByRole("group", { name: "Định dạng có điều kiện" });
  // Leftovers of earlier runs first (once the settings are loaded).
  await expect(formatting.getByRole("button", { name: "Thêm quy tắc" })).toBeVisible();
  const del = formatting.getByRole("button", { name: "Xoá quy tắc" });
  while ((await del.count()) > 0) {
    const saved = putSettings();
    await del.first().click();
    await saved;
  }
  await formatting.getByRole("button", { name: "Thêm quy tắc" }).click();
  await formatting.getByRole("textbox", { name: "Có chứa" }).fill(mark);
  let saved = putSettings();
  await formatting.getByRole("textbox", { name: "Tên quy tắc" }).click(); // leaving the field saves it
  expect((await saved).ok()).toBeTruthy();
  saved = putSettings();
  await formatting.getByRole("combobox", { name: "Màu" }).click({ force: true });
  await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Tím" }).click();
  expect((await saved).ok()).toBeTruthy();
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `out/calendar-formatting-settings-${page.viewportSize()?.width}.png` });

  try {
    // A new event at the next hour: purple (#6b2fa0) on the calendar, its own colour stays blue.
    await page.goto("/calendar");
    await page.getByRole("button", { name: "Sự kiện mới" }).click();
    const dialog = page.getByRole("dialog", { name: "Sự kiện mới" });
    await dialog.getByRole("textbox", { name: "Tiêu đề" }).fill(title);
    const created = page.waitForResponse((r) => r.url().endsWith("/api/v1/calendar/events") && r.request().method() === "POST");
    await dialog.getByRole("button", { name: "Lưu" }).click();
    expect((await created).ok()).toBeTruthy();
    const event = page.getByRole("button", { name: new RegExp(title) }).filter({ visible: true }).first();
    await expect(event).toHaveAttribute("style", /6b2fa0|107, 47, 160/i);
    await page.screenshot({ path: `out/calendar-formatting-${page.viewportSize()?.width}.png` });
    await event.click();
    const view = page.getByRole("dialog").filter({ has: page.getByRole("button", { name: "Xoá" }) });
    await view.getByRole("button", { name: "Xoá" }).click();
    const gone = page.waitForResponse((r) => r.url().includes("/api/v1/calendar/events/") && r.request().method() === "DELETE");
    await page.locator(".ant-modal-confirm-btns .ant-btn-dangerous").click();
    expect((await gone).ok()).toBeTruthy();
  } finally {
    await page.goto("/settings");
    await expect(page.getByRole("group", { name: "Định dạng có điều kiện" }).getByRole("button", { name: "Thêm quy tắc" })).toBeVisible();
    const rules = page.getByRole("group", { name: "Định dạng có điều kiện" }).getByRole("button", { name: "Xoá quy tắc" });
    while ((await rules.count()) > 0) {
      const done = putSettings();
      await rules.first().click();
      await done;
    }
  }
});

test("text size of the message list and reading pane", async ({ page }) => {
  const putSettings = () => page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  await signIn(page, "emma.smith@bluemail.test", "/settings?tab=appearance");
  let saved = putSettings();
  await page.getByRole("radio", { name: "Lớn", exact: true }).click();
  expect((await saved).ok()).toBeTruthy();
  try {
    await page.goto("/mail/inbox");
    const list = page.locator(".bm-conv-list").first();
    await expect(list).toBeVisible();
    await expect.poll(() => list.evaluate((el) => getComputedStyle(el).zoom)).toBe("1.15");
    await expectNoHorizontalScroll(page);
    await page.screenshot({ path: `out/text-size-large-${page.viewportSize()?.width}.png` });
  } finally {
    await page.goto("/settings?tab=appearance");
    saved = putSettings();
    await page.getByRole("radio", { name: "Vừa", exact: true }).click();
    await saved;
  }
});

test("sender images can be hidden in the message list", async ({ page }) => {
  const putSettings = () => page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  const toggle = page.getByRole("checkbox", { name: "Hiện ảnh người gửi trong danh sách thư" });
  if (await toggle.isChecked()) {
    const saved = putSettings();
    await toggle.click();
    await saved;
  }
  try {
    await page.goto("/mail/inbox");
    await expect(page.locator(".bm-conv").first()).toBeVisible();
    await expect(page.locator(".bm-avatar").filter({ visible: true })).toHaveCount(0);
    await expectNoHorizontalScroll(page);
    await page.screenshot({ path: `out/sender-images-off-${page.viewportSize()?.width}.png` });
  } finally {
    await page.goto("/settings");
    const on = page.getByRole("checkbox", { name: "Hiện ảnh người gửi trong danh sách thư" });
    if (!(await on.isChecked())) {
      const saved = putSettings();
      await on.click();
      await saved;
    }
  }
  // The phone list has no avatars at all; on a computer they come back.
  if (!isPhone(page)) {
    await page.goto("/mail/inbox");
    await expect(page.locator(".bm-avatar").filter({ visible: true }).first()).toBeVisible();
  }
});

test("link preview: a pasted web address gets a card", async ({ page }) => {
  test.skip(isPhone(page), "same editor on phones");
  await signIn(page, "emma.smith@bluemail.test");
  await openCompose(page);
  const body = page.locator(".ProseMirror").first();
  await body.click();
  const url = "https://example.com/";
  const preview = page.waitForResponse((r) => r.url().includes("/api/v1/mail/link-preview"));
  await body.evaluate((el, u) => {
    const dt = new DataTransfer();
    dt.setData("text/plain", u);
    el.dispatchEvent(new ClipboardEvent("paste", { clipboardData: dt, bubbles: true, cancelable: true }));
  }, url);
  const answer = await (await preview).json() as { data: { title: string } | null };
  test.skip(answer.data === null, "the dev machine cannot reach example.com");
  const card = body.locator("table");
  await expect(card.getByRole("link", { name: answer.data!.title })).toHaveAttribute("href", url);
  await expect(card).toContainText("example.com");
  await expect(body.getByText(url, { exact: true })).toBeVisible();
  // Typing goes on after the link, not into the card.
  await page.keyboard.type(" tiếp");
  await expect(card).not.toContainText("tiếp");
  await page.screenshot({ path: `out/link-preview-${page.viewportSize()?.width}.png` });
  await page.getByRole("button", { name: "Huỷ thư nháp" }).click();
});

test("calendar time scale: 15 minutes makes an hour four rows", async ({ page }) => {
  test.skip(isPhone(page), "same grid on phones");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  const putSettings = () => page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  const pick = async (label: string) => {
    const saved = putSettings();
    await page.getByRole("combobox", { name: "Độ chia thời gian" }).click({ force: true });
    await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: new RegExp(`^${label}$`) }).click();
    expect((await saved).ok()).toBeTruthy();
  };
  await pick("15 phút");
  try {
    await page.goto("/calendar");
    const hour = page.locator(".bm-cal-hours .bm-cal-hour").nth(9);
    await expect.poll(() => hour.evaluate((el) => el.getBoundingClientRect().height)).toBe(96);
    await expectNoHorizontalScroll(page);
    await page.screenshot({ path: `out/time-scale-15-${page.viewportSize()?.width}.png` });
  } finally {
    await page.goto("/settings");
    await pick("30 phút");
  }
});

test("default message font: the editor writes in it", async ({ page }) => {
  test.skip(isPhone(page), "same editor on phones");
  const putSettings = () => page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  const pick = async (box: string, label: string) => {
    const saved = putSettings();
    await page.getByRole("combobox", { name: box }).click({ force: true });
    await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: new RegExp(`^${label}$`) }).click();
    expect((await saved).ok()).toBeTruthy();
  };
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  await pick("Kiểu chữ mặc định", "Có chân");
  await pick("Cỡ chữ mặc định", "Lớn");
  try {
    await page.goto("/mail/inbox");
    await openCompose(page);
    const body = page.locator(".ProseMirror").first();
    await body.fill("Kính gửi anh chị,");
    await expect(body).toHaveCSS("font-family", /Georgia/);
    await expect(body).toHaveCSS("font-size", "18px");
    await page.screenshot({ path: `out/default-font-${page.viewportSize()?.width}.png` });
    await page.getByRole("button", { name: "Huỷ thư nháp" }).click();
  } finally {
    await page.goto("/settings");
    await pick("Kiểu chữ mặc định", "Mặc định");
    await pick("Cỡ chữ mặc định", "Bình thường");
  }
});

test("events from email: a flight confirmation from an authenticated domain lands on the calendar", async ({ page }) => {
  test.skip(isPhone(page), "same calendar on phones");
  test.setTimeout(180_000);
  const putSettings = () => page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  const toggle = page.getByRole("switch", { name: /^Sự kiện từ thư/ });
  let saved = putSettings();
  await toggle.click();
  await saved;
  const goTo = async () => {
    await page.goto("/calendar");
    const box = page.getByRole("textbox", { name: "Đến ngày" });
    await box.click();
    await box.fill("2027-09-14");
    const loaded = page.waitForResponse((r) => r.url().includes("/api/v1/calendar/events?"));
    await box.press("Enter");
    await loaded; // the week's events are in before anything counts them
    await page.keyboard.press("Escape");
  };
  try {
    // doitac.test signs with DKIM through its Postfix: DMARC passes at our MX.
    const tag = tag6();
    execFileSync("docker", ["compose", "-p", "bluemail-dev", "-f", "../../deploy/docker-compose.dev.yml", "--env-file", "../../deploy/.env.dev",
      "exec", "-T", "tools", "python", "/work/tests/interop/send_booking.py", "emma.smith@bluemail.test", tag], { env: { ...process.env, MSYS_NO_PATHCONV: "1" } });
    await expect(async () => {
      await goTo();
      await expect(page.getByRole("button", { name: /Chuyến bay VN213 HAN → SGN/ }).filter({ visible: true }).first()).toBeVisible({ timeout: 3_000 });
    }).toPass({ timeout: 90_000, intervals: [3_000] });
    await expect(page.locator(".ant-picker-dropdown:visible")).toHaveCount(0);
    await page.screenshot({ path: `out/events-from-email-${page.viewportSize()?.width}.png` });
  } finally {
    // Remove the flights this test (or an earlier run) added, and turn the option off again.
    await goTo();
    const flights = page.getByRole("button", { name: /Chuyến bay VN213/ }).filter({ visible: true });
    while ((await flights.count()) > 0) {
      await flights.first().click();
      const view = page.getByRole("dialog").filter({ has: page.getByRole("button", { name: "Xoá" }) });
      await view.getByRole("button", { name: "Xoá" }).click();
      const gone = page.waitForResponse((r) => r.url().includes("/api/v1/calendar/events/") && r.request().method() === "DELETE");
      await page.locator(".ant-modal-confirm-btns .ant-btn-dangerous").click();
      await gone;
      await expect(view).toBeHidden();
    }
    await page.goto("/settings");
    saved = putSettings();
    await page.getByRole("switch", { name: /^Sự kiện từ thư/ }).click();
    await saved;
  }
});

const tag6 = () => Math.random().toString(36).slice(2, 8);

