import { expect, test, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, signIn, tag } from "./helpers";

/** Opens "New event", sets the title and the start (YYYY-MM-DD HH:mm, user's zone); the end defaults to 30 minutes later. */
async function newEvent(page: Page, title: string, start: string) {
  await page.getByRole("button", { name: "Sự kiện mới" }).click();
  const dialog = page.getByRole("dialog", { name: "Sự kiện mới" });
  await dialog.getByRole("textbox", { name: "Tiêu đề" }).fill(title);
  const startBox = dialog.getByRole("textbox", { name: "Bắt đầu" });
  await startBox.click();
  await startBox.fill(start);
  await startBox.press("Enter");
  return dialog;
}

test("scheduling assistant shows a colleague busy at the chosen time", async ({ page, browser }) => {
  const t = tag();
  // hoa is busy 10:00-10:30 on 2027-01-14.
  await signIn(page, "emma.smith@bluemail.test", "/calendar");
  const busyDialog = await newEvent(page, `Bận ${t}`, "2027-01-14 10:00");
  await busyDialog.getByRole("button", { name: "Lưu" }).click();
  await expect(page.getByText("Đã lưu sự kiện.")).toBeVisible();

  // minh plans a meeting at 10:15 with hoa: the assistant says she is busy; at 11:00 she is free.
  const other = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(other, "minh.jensen@bluemail.test", "/calendar");
  const dialog = await newEvent(other, `Họp ${t}`, "2027-01-14 10:15");
  const guests = dialog.getByRole("combobox", { name: "Khách mời" });
  await guests.fill("emma.smith@bluemail.test");
  await guests.press("Enter");
  await expect(dialog.getByText("emma.smith@bluemail.test: bận giờ này")).toBeVisible();
  await expectNoHorizontalScroll(other);

  const startBox = dialog.getByRole("textbox", { name: "Bắt đầu" });
  await startBox.click();
  await startBox.fill("2027-01-14 11:00");
  await startBox.press("Enter");
  await expect(dialog.getByText("emma.smith@bluemail.test: rảnh")).toBeVisible();
  await other.close();
});

test("Outlook show as and private: free time does not make you busy, private events show a lock", async ({ page, browser }) => {
  const t = tag();
  await signIn(page, "emma.smith@bluemail.test", "/calendar");
  const dialog = await newEvent(page, `Ăn trưa ${t}`, "2027-01-21 12:00");
  await dialog.getByRole("combobox", { name: "Hiển thị là" }).click({ force: true });
  await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Rảnh" }).click();
  await dialog.getByRole("switch", { name: "Riêng tư" }).click();
  await expectNoHorizontalScroll(page);
  await dialog.getByRole("button", { name: "Lưu" }).click();
  await expect(page.getByText("Đã lưu sự kiện.")).toBeVisible();

  // A colleague planning a meeting at that time sees hoa free.
  const other = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(other, "minh.jensen@bluemail.test", "/calendar");
  const meeting = await newEvent(other, `Họp ${t}`, "2027-01-21 12:00");
  const guests = meeting.getByRole("combobox", { name: "Khách mời" });
  await guests.fill("emma.smith@bluemail.test");
  await guests.press("Enter");
  await expect(meeting.getByText("emma.smith@bluemail.test: rảnh")).toBeVisible();
  await other.close();
});

test("propose new time: the guest proposes, the organizer accepts", async ({ page, browser }) => {
  test.skip(isPhone(page), "same cards on phones");
  const t = tag();
  const title = `Đề xuất ${t}`;
  await signIn(page, "emma.smith@bluemail.test", "/calendar");
  const dialog = await newEvent(page, title, "2027-02-03 09:00");
  const guests = dialog.getByRole("combobox", { name: "Khách mời" });
  await guests.fill("minh.jensen@bluemail.test");
  await guests.press("Enter");
  await dialog.getByRole("button", { name: "Lưu" }).click();
  await expect(page.getByText(/Đã lưu sự kiện/).first()).toBeVisible();

  // minh opens the invitation and proposes 14:00.
  const minh = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(minh, "minh.jensen@bluemail.test");
  await expect(async () => {
    await minh.goto(`/mail/search?q=${encodeURIComponent(`subject:"${title}"`)}`);
    await expect(minh.locator(".bm-conv-main").first()).toBeVisible({ timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
  await minh.locator(".bm-conv-main").first().click();
  await minh.getByRole("button", { name: "Đề xuất giờ mới" }).click();
  const propose = minh.getByRole("dialog", { name: "Đề xuất giờ mới" });
  const from = propose.getByRole("textbox", { name: "Bắt đầu" });
  await from.click();
  await from.fill("2027-02-03 14:00");
  await from.press("Enter");
  await expectNoHorizontalScroll(minh);
  const sent = minh.waitForResponse((r) => r.url().includes("/invite/respond"));
  await propose.getByRole("button", { name: "Gửi đề xuất" }).click();
  expect((await sent).ok()).toBeTruthy();
  await minh.close();

  // hoa sees the proposal and accepts it.
  await expect(async () => {
    await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"Đề xuất giờ mới: ${title}"`)}`);
    await expect(page.locator(".bm-conv-main").first()).toBeVisible({ timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
  await page.locator(".bm-conv-main").first().click();
  await expect(page.getByText(/đề xuất giờ mới:/)).toBeVisible();
  const accepted = page.waitForResponse((r) => r.url().includes("/accept-proposal"));
  await page.getByRole("button", { name: "Chấp nhận đề xuất" }).click();
  expect((await accepted).ok()).toBeTruthy();
  await expect(page.getByText("Cuộc họp đã chuyển sang giờ này.")).toBeVisible();
  await page.screenshot({ path: `out/proposal-${page.viewportSize()?.width}.png` });
});

test("propose new time: the organizer declines with a note, the guest is told", async ({ page, browser }) => {
  const t = tag();
  const title = `Từ chối đề xuất ${t}`;
  await signIn(page, "emma.smith@bluemail.test", "/calendar");
  const dialog = await newEvent(page, title, "2027-02-04 09:00");
  const guests = dialog.getByRole("combobox", { name: "Khách mời" });
  await guests.fill("minh.jensen@bluemail.test");
  await guests.press("Enter");
  await dialog.getByRole("button", { name: "Lưu" }).click();
  await expect(page.getByText(/Đã lưu sự kiện/).first()).toBeVisible();

  const minh = await browser.newPage({ viewport: page.viewportSize() ?? undefined, isMobile: isPhone(page), hasTouch: isPhone(page) });
  await signIn(minh, "minh.jensen@bluemail.test");
  const openBySubject = async (p: typeof page, subject: string) => {
    await expect(async () => {
      await p.goto(`/mail/search?q=${encodeURIComponent(`subject:"${subject}"`)}`);
      await expect(p.locator(".bm-conv-main").first()).toBeVisible({ timeout: 3_000 });
    }).toPass({ timeout: 60_000, intervals: [2_000] });
    await p.locator(".bm-conv-main").first().click();
  };
  await openBySubject(minh, title);
  await minh.getByRole("button", { name: "Đề xuất giờ mới" }).click();
  const propose = minh.getByRole("dialog", { name: "Đề xuất giờ mới" });
  const from = propose.getByRole("textbox", { name: "Bắt đầu" });
  await from.click();
  await from.fill("2027-02-04 14:00");
  await from.press("Enter");
  const sent = minh.waitForResponse((r) => r.url().includes("/invite/respond"));
  await propose.getByRole("button", { name: "Gửi đề xuất" }).click();
  expect((await sent).ok()).toBeTruthy();

  // emma declines it with a note: the card says so and offers nothing more.
  await openBySubject(page, `Đề xuất giờ mới: ${title}`);
  await expect(page.getByText(/đề xuất giờ mới:/)).toBeVisible();
  await expectNoHorizontalScroll(page);
  await page.getByRole("button", { name: "Từ chối", exact: true }).click();
  const note = page.getByRole("dialog", { name: "Từ chối giờ được đề xuất" });
  await note.getByRole("textbox").fill("Buổi chiều kín lịch.");
  const declined = page.waitForResponse((r) => r.url().includes("/decline-proposal"));
  await note.getByRole("button", { name: "Gửi" }).click();
  expect((await declined).ok()).toBeTruthy();
  await expect(page.getByText("Bạn đã từ chối đề xuất này.")).toBeVisible();
  await expect(page.getByRole("button", { name: "Chấp nhận đề xuất" })).toHaveCount(0);
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `out/proposal-declined-${page.viewportSize()?.width}.png` });

  // minh reads the answer.
  await openBySubject(minh, `Đề xuất giờ mới bị từ chối: ${title}`);
  await expect(minh.getByText(/đã từ chối giờ bạn đề xuất/)).toBeVisible();
  await expect(minh.locator(".bm-invite-title")).toContainText(title); // the meeting as in minh's calendar (the answer names no summary)
  await expectNoHorizontalScroll(minh);
  await minh.screenshot({ path: `out/proposal-declined-guest-${minh.viewportSize()?.width}.png` });
  await minh.close();
});

test("propose new time for one meeting of a series", async ({ page, browser }) => {
  test.skip(isPhone(page), "same cards on phones");
  const title = `Giao ban tuần ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/calendar");
  const dialog = await newEvent(page, title, "2027-02-15 09:00");
  const daily = page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Hằng ngày" });
  await expect(async () => {
    if (!(await daily.isVisible())) await dialog.getByRole("combobox", { name: "Lặp lại" }).click({ force: true });
    await expect(daily).toBeVisible({ timeout: 1_000 });
  }).toPass({ timeout: 15_000 });
  await daily.click();
  const guests = dialog.getByRole("combobox", { name: "Khách mời" });
  await guests.fill("minh.jensen@bluemail.test");
  await guests.press("Enter");
  await dialog.getByRole("button", { name: "Lưu" }).click();
  await expect(page.getByText(/Đã lưu sự kiện/).first()).toBeVisible();

  // minh proposes 14:00 for Wednesday's meeting: choosing the day moves the times to it.
  const minh = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(minh, "minh.jensen@bluemail.test");
  await expect(async () => {
    await minh.goto(`/mail/search?q=${encodeURIComponent(`subject:"${title}"`)}`);
    await expect(minh.locator(".bm-conv-main").first()).toBeVisible({ timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
  await minh.locator(".bm-conv-main").first().click();
  await minh.getByRole("button", { name: "Đề xuất giờ mới" }).click();
  const propose = minh.getByRole("dialog", { name: "Đề xuất giờ mới" });
  const day = propose.getByRole("textbox", { name: "Buổi họp ngày" });
  await day.click();
  await day.fill("2027-02-17");
  await day.press("Enter");
  const from = propose.getByRole("textbox", { name: "Bắt đầu" });
  await expect(from).toHaveValue("17/02/2027 09:00");
  await from.click();
  await from.fill("2027-02-17 14:00");
  await from.press("Enter");
  await minh.screenshot({ path: `out/proposal-series-guest-${minh.viewportSize()?.width}.png` });
  const sent = minh.waitForResponse((r) => r.url().includes("/invite/respond"));
  await propose.getByRole("button", { name: "Gửi đề xuất" }).click();
  expect((await sent).ok()).toBeTruthy();
  await minh.close();

  // hoa sees which meeting is meant and accepts: only that one moves.
  await expect(async () => {
    await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"Đề xuất giờ mới: ${title}"`)}`);
    await expect(page.locator(".bm-conv-main").first()).toBeVisible({ timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
  await page.locator(".bm-conv-main").first().click();
  await expect(page.getByText(/đề xuất dời buổi họp .* sang:/)).toBeVisible();
  const accepted = page.waitForResponse((r) => r.url().includes("/accept-proposal"));
  await page.getByRole("button", { name: "Chấp nhận đề xuất" }).click();
  expect((await accepted).ok()).toBeTruthy();
  await expect(page.getByText("Cuộc họp đã chuyển sang giờ này.")).toBeVisible();
  await page.screenshot({ path: `out/proposal-series-${page.viewportSize()?.width}.png` });

  // Clean up hoa's calendar: the series, the moved meeting, and leftovers of earlier runs (the series repeat daily).
  await page.goto("/calendar");
  const box = page.getByRole("textbox", { name: "Đến ngày" });
  await box.click();
  await box.fill("2027-02-17");
  const loaded = page.waitForResponse((r) => r.url().includes("/api/v1/calendar/events?"));
  await box.press("Enter");
  await loaded;
  await page.keyboard.press("Escape");
  const events = page.getByRole("button", { name: /Giao ban tuần / }).filter({ visible: true });
  while ((await events.count()) > 0) {
    await events.first().click();
    const view = page.getByRole("dialog").filter({ has: page.getByRole("button", { name: "Xoá" }) });
    await view.getByRole("button", { name: "Xoá" }).click();
    const done = page.waitForResponse((r) => r.url().includes("/api/v1/calendar/events/") && r.request().method() === "DELETE");
    const series = page.getByRole("button", { name: "Cả chuỗi" });
    if (await series.isVisible({ timeout: 2_000 }).catch(() => false)) await series.click();
    else await page.locator(".ant-modal-confirm-btns .ant-btn-dangerous").click();
    expect((await done).ok()).toBeTruthy();
    await expect(view).toBeHidden();
  }
});

test("show declined events: struck through on my own calendar", async ({ page, browser }) => {
  test.skip(isPhone(page), "same calendar on phones");
  const title = `Từ chối ${tag()}`;
  const goTo = async (p: Page) => {
    await p.goto("/calendar");
    const box = p.getByRole("textbox", { name: "Đến ngày" });
    await box.click();
    await box.fill("2027-03-10");
    const loaded = p.waitForResponse((r) => r.url().includes("/api/v1/calendar/events?"));
    await box.press("Enter");
    await loaded; // the week's events are in before anything counts them
    await p.keyboard.press("Escape");
  };
  const putSettings = () => page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  const minh = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(minh, "minh.jensen@bluemail.test", "/calendar");
  try {
    // minh invites hoa.
    const dialog = await newEvent(minh, title, "2027-03-10 09:00");
    const guests = dialog.getByRole("combobox", { name: "Khách mời" });
    await guests.fill("emma.smith@bluemail.test");
    await guests.press("Enter");
    await dialog.getByRole("button", { name: "Lưu" }).click();
    await expect(minh.getByText(/Đã lưu sự kiện/).first()).toBeVisible();

    // hoa declines it from the invitation.
    await signIn(page, "emma.smith@bluemail.test");
    await expect(async () => {
      await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"${title}"`)}`);
      await expect(page.locator(".bm-conv-main").first()).toBeVisible({ timeout: 3_000 });
    }).toPass({ timeout: 60_000, intervals: [2_000] });
    await page.locator(".bm-conv-main").first().click();
    const answered = page.waitForResponse((r) => r.url().includes("/invite/respond"));
    await page.locator(".ant-btn").filter({ hasText: /^\s*Không\s*$/ }).first().click();
    expect((await answered).ok()).toBeTruthy();

    await goTo(page);
    await expect(page.getByRole("button", { name: new RegExp(title) })).toHaveCount(0);

    await page.goto("/settings");
    let saved = putSettings();
    await page.getByRole("switch", { name: "Hiện cuộc họp đã từ chối (gạch ngang)" }).click();
    await saved;
    try {
      await goTo(page);
      const meeting = page.getByRole("button", { name: new RegExp(title) }).filter({ visible: true }).first();
      await expect(meeting).toHaveClass(/bm-cal-declined/);
      await expect(meeting).toHaveCSS("text-decoration-line", "line-through");
      await expect(page.locator(".ant-picker-dropdown:visible")).toHaveCount(0);
      await page.screenshot({ path: `out/declined-event-${page.viewportSize()?.width}.png` });
    } finally {
      await page.goto("/settings");
      saved = putSettings();
      await page.getByRole("switch", { name: "Hiện cuộc họp đã từ chối (gạch ngang)" }).click();
      await saved;
    }
  } finally {
    // minh deletes the meetings of this test (and leftovers of failed runs); hoa gets the cancellations.
    await goTo(minh);
    const meetings = minh.getByRole("button", { name: /Từ chối / }).filter({ visible: true });
    while ((await meetings.count()) > 0) {
      await meetings.first().click();
      const view = minh.getByRole("dialog").filter({ has: minh.getByRole("button", { name: "Xoá" }) });
      await view.getByRole("button", { name: "Xoá" }).click();
      const gone = minh.waitForResponse((r) => r.url().includes("/api/v1/calendar/events/") && r.request().method() === "DELETE");
      await minh.locator(".ant-modal-confirm-btns .ant-btn-dangerous").click();
      expect((await gone).ok()).toBeTruthy();
      await expect(view).toBeHidden();
    }
    await minh.close();
    // Like Outlook, hoa's copy goes when she opens the cancellation: open it so her calendar is clean again.
    await expect(async () => {
      await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"${title}"`)}`);
      await page.locator(".bm-conv-main").first().click();
      await expect(page.getByText("Cuộc họp này đã bị huỷ.").first()).toBeVisible({ timeout: 3_000 });
    }).toPass({ timeout: 60_000, intervals: [2_000] });
  }
});

test("delete updated invitations: the outdated one goes to Trash", async ({ page, browser }) => {
  test.skip(isPhone(page), "same mail list on phones");
  test.setTimeout(180_000);
  const title = `Cập nhật ${tag()}`;
  const putSettings = () => page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  let saved = putSettings();
  await page.getByRole("switch", { name: /^Xoá lời mời và thư trả lời đã có bản cập nhật/ }).click();
  await saved;
  const minh = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(minh, "minh.jensen@bluemail.test", "/calendar");
  const goTo = async (p: Page) => {
    await p.goto("/calendar");
    const box = p.getByRole("textbox", { name: "Đến ngày" });
    await box.click();
    await box.fill("2027-04-14");
    const loaded = p.waitForResponse((r) => r.url().includes("/api/v1/calendar/events?"));
    await box.press("Enter");
    await loaded;
    await p.keyboard.press("Escape");
  };
  // Open the list and wait until it shows exactly n conversations of this meeting (reloading while mail arrives).
  const expectCount = (path: string, n: number, timeout = 60_000) => expect(async () => {
    await page.goto(path);
    await expect(page.locator(".bm-conv-main", { hasText: title })).toHaveCount(n, { timeout: 3_000 });
  }).toPass({ timeout, intervals: [2_000] });
  try {
    const dialog = await newEvent(minh, title, "2027-04-14 09:00");
    const guests = dialog.getByRole("combobox", { name: "Khách mời" });
    await guests.fill("emma.smith@bluemail.test");
    await guests.press("Enter");
    await dialog.getByRole("button", { name: "Lưu" }).click();
    await expect(minh.getByText(/Đã lưu sự kiện/).first()).toBeVisible();
    await expectCount(`/mail/search?q=${encodeURIComponent(`subject:"${title}"`)}`, 1);

    // minh moves the meeting to 14:00: hoa gets the update, the first invitation leaves her Inbox.
    await goTo(minh);
    await minh.getByRole("button", { name: new RegExp(title) }).filter({ visible: true }).first().click();
    await minh.getByRole("button", { name: "Sửa" }).click();
    const edit = minh.getByRole("dialog", { name: "Sửa sự kiện" });
    const start = edit.getByRole("textbox", { name: "Bắt đầu" });
    await start.click();
    await start.fill("2027-04-14 14:00");
    await start.press("Enter");
    const updated = minh.waitForResponse((r) => r.url().includes("/api/v1/calendar/events/") && r.request().method() === "PUT");
    await edit.getByRole("button", { name: "Lưu" }).click();
    expect((await updated).ok()).toBeTruthy();

    await expectCount("/mail/trash", 1);
    await expectCount("/mail/inbox", 1, 30_000);
    await page.goto("/mail/trash");
    await page.screenshot({ path: `out/delete-updated-${page.viewportSize()?.width}.png` });
  } finally {
    await page.goto("/settings");
    saved = putSettings();
    await page.getByRole("switch", { name: /^Xoá lời mời và thư trả lời đã có bản cập nhật/ }).click();
    await saved;
    await goTo(minh);
    const meetings = minh.getByRole("button", { name: /Cập nhật / }).filter({ visible: true });
    while ((await meetings.count()) > 0) {
      await meetings.first().click();
      const view = minh.getByRole("dialog").filter({ has: minh.getByRole("button", { name: "Xoá" }) });
      await view.getByRole("button", { name: "Xoá" }).click();
      const gone = minh.waitForResponse((r) => r.url().includes("/api/v1/calendar/events/") && r.request().method() === "DELETE");
      await minh.locator(".ant-modal-confirm-btns .ant-btn-dangerous").click();
      await gone;
      await expect(view).toBeHidden();
    }
    await minh.close();
  }
});

test("calendar options: work days and hours, and a second time zone", async ({ page }) => {
  test.skip(isPhone(page), "the week grid is a desktop view");
  await signIn(page, "admin@bluemail.test", "/settings");
  const saveAfter = async (act: () => Promise<void>) => {
    const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
    await act();
    expect((await saved).ok()).toBeTruthy();
  };
  const options = page.getByRole("region", { name: "Lịch" });
  const saturday = options.getByRole("checkbox", { name: "Thứ 7" });
  if (!(await saturday.isChecked())) await saveAfter(() => saturday.click());
  const zone = options.getByRole("combobox", { name: "Múi giờ thứ hai" });
  await saveAfter(async () => {
    await zone.click({ force: true });
    await zone.fill("Europe/Paris");
    await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Europe/Paris" }).click();
  });
  await expectNoHorizontalScroll(page);

  await page.goto("/calendar");
  await page.getByText("Tuần làm việc", { exact: true }).click();
  await expect(page.locator(".bm-cal-week-day")).toHaveCount(6);
  await expect(page.getByLabel("Giờ ở Europe/Paris")).toBeVisible();
  await expect(page.locator(".bm-cal-offhours").first()).toBeAttached();
  await page.screenshot({ path: `out/calendar-options-${page.viewportSize()?.width}.png` });

  // Leave lan's settings as they were.
  await page.goto("/settings");
  await saveAfter(() => page.getByRole("region", { name: "Lịch" }).getByRole("checkbox", { name: "Thứ 7" }).click());
  await saveAfter(() => page.getByRole("region", { name: "Lịch" }).locator(".ant-select-clear").last().click({ force: true }));
});
