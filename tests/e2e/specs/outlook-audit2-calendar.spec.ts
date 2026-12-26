import { expect, test, type Browser, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, signIn, tag } from "./helpers";

// docs/11 audit, batch 2 (2026-12-08): calendar rows marked ✅ that no test drove yet. Each test removes what it adds.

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

async function addGuest(dialog: ReturnType<Page["getByRole"]>, address: string) {
  const guests = dialog.getByRole("combobox", { name: "Khách mời" });
  await guests.fill(address);
  await guests.press("Enter");
}

/** Shows the week of `day` (YYYY-MM-DD) and waits for its events. */
async function goTo(page: Page, day: string) {
  await page.goto("/calendar");
  const box = page.getByRole("textbox", { name: "Đến ngày" });
  await box.click();
  await box.fill(day);
  const loaded = page.waitForResponse((r) => r.url().includes("/api/v1/calendar/events?"));
  await box.press("Enter");
  await loaded;
  await page.keyboard.press("Escape");
}

/** Opens an event shown on the calendar and returns its dialog. */
async function openEvent(page: Page, title: string) {
  await page.getByRole("button", { name: new RegExp(title) }).filter({ visible: true }).first().click();
  return page.getByRole("dialog").filter({ has: page.getByRole("button", { name: "Xoá" }) });
}

/** Deletes the open event (a meeting: the guests are told). */
async function deleteOpen(page: Page, view: ReturnType<Page["getByRole"]>) {
  await view.getByRole("button", { name: "Xoá" }).click();
  const done = page.waitForResponse((r) => r.url().includes("/api/v1/calendar/events/") && r.request().method() === "DELETE");
  await page.locator(".ant-modal-confirm-btns .ant-btn-dangerous, .ant-modal-confirm-btns .ant-btn-primary").last().click();
  expect((await done).ok()).toBeTruthy();
}

async function other(browser: Browser, page: Page, email: string, path = "/mail/inbox"): Promise<Page> {
  const p = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(p, email, path);
  return p;
}

async function waitForMail(page: Page, subject: string) {
  await expect(async () => {
    await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"${subject}"`)}`);
    await expect(page.locator(".bm-conv-main").first()).toBeVisible({ timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
}

test("Day, Work week, Week, Month and Schedule views; Today, Back and Forward", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test", "/calendar");
  const views = page.getByRole("radiogroup").or(page.locator(".ant-segmented")).first();
  for (const name of ["Ngày", "Tuần làm việc", "Tuần", "Tháng", "Lịch biểu"]) {
    const loaded = page.waitForResponse((r) => r.url().includes("/api/v1/calendar/events?")).catch(() => null);
    await views.getByText(name, { exact: true }).click();
    await loaded;
    if (name === "Tháng") await expect(page.getByRole("grid", { name: "Tháng" })).toBeVisible();
    if (name === "Lịch biểu") await expect(page.getByRole("list", { name: "Lịch biểu" })).toBeVisible();
    await expectNoHorizontalScroll(page);
  }
  await views.getByText("Tuần", { exact: true }).click();
  const title = async () => (await page.locator(".bm-cal-title, .bm-cal-toolbar h4, .bm-cal-toolbar .ant-typography").first().innerText()).trim();
  const now = await title();
  await page.getByRole("button", { name: "Sau", exact: true }).click();
  await expect.poll(title).not.toBe(now);
  await page.getByRole("button", { name: "Trước", exact: true }).click();
  await expect.poll(title).toBe(now);
  await page.getByRole("button", { name: "Sau", exact: true }).click();
  await page.getByRole("button", { name: "Hôm nay" }).click();
  await expect.poll(title).toBe(now);
});

test("Share my calendar with a colleague who opens it; Calendar groups; Publish online as an ICS link", async ({ page, browser }) => {
  const title = `Lịch chia sẻ ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/calendar");
  // A link left by a failed run: making a new one would ask first.
  await page.evaluate(() => fetch("/api/v1/calendar/feed", { method: "PUT", headers: { "Content-Type": "application/json", "X-BlueMail-Csrf": "1" }, body: JSON.stringify({ detail: null }) }));
  await goTo(page, "2027-04-07");
  const dialog = await newEvent(page, title, "2027-04-07 09:00");
  await dialog.getByRole("button", { name: "Lưu" }).click();
  await expect(page.getByText("Đã lưu sự kiện.")).toBeVisible();

  await page.getByRole("button", { name: "Chia sẻ" }).first().click();
  const share = page.getByRole("dialog", { name: "Chia sẻ lịch của tôi" });
  await share.getByRole("textbox", { name: "Địa chỉ email của đồng nghiệp" }).fill("minh.jensen@bluemail.test");
  const shared = page.waitForResponse((r) => r.url().endsWith("/api/v1/calendar/shares") && r.request().method() === "PUT");
  await share.getByRole("button", { name: "Chia sẻ", exact: true }).click();
  expect((await shared).ok()).toBeTruthy();
  await expect(share.getByText("minh.jensen@bluemail.test")).toBeVisible();

  // Publish: a secret link with busy times only; the feed is an iCalendar file.
  const published = page.waitForResponse((r) => r.url().endsWith("/api/v1/calendar/feed") && r.request().method() === "PUT");
  await share.getByRole("button", { name: /^(Tạo đường dẫn|Tạo đường dẫn mới)$/ }).click();
  expect((await published).ok()).toBeTruthy();
  const link = (await share.locator(".bm-break-all").innerText()).trim();
  expect(link).toMatch(/^https?:\/\//);
  const ics = await page.request.get(link.replace(/^https?:\/\/[^/]+/, ""));
  expect(ics.status()).toBe(200);
  expect(await ics.text()).toContain("BEGIN:VCALENDAR");
  await expectNoHorizontalScroll(page);

  const minh = await other(browser, page, "minh.jensen@bluemail.test", "/calendar");
  try {
    await goTo(minh, "2027-04-07");
    if (isPhone(page)) {
      const others = minh.getByRole("combobox", { name: "Hiện lịch của người khác" });
      await others.click({ force: true });
      await minh.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: /Emma/i }).first().click();
      await minh.keyboard.press("Escape");
    } else {
      await minh.getByRole("group", { name: "Hiện lịch của người khác" }).getByRole("checkbox", { name: /Emma/i }).check();
    }
    await expect(minh.getByRole("button", { name: new RegExp(title) }).filter({ visible: true }).first()).toBeVisible();

    // Calendar Groups: the calendars shown now, saved under a name, then deleted.
    const group = `Nhóm ${tag()}`;
    await minh.getByRole("button", { name: "Nhóm lịch" }).click();
    await minh.getByRole("menuitem", { name: "Lưu các lịch đang hiện thành nhóm" }).click();
    const naming = minh.getByRole("dialog", { name: "Lưu các lịch đang hiện thành nhóm" });
    await naming.getByRole("textbox", { name: "Tên nhóm" }).fill(group);
    const saved = minh.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
    await naming.getByRole("button", { name: /OK|Đồng ý|Lưu/ }).click();
    expect((await saved).ok()).toBeTruthy();
    await minh.getByRole("button", { name: "Nhóm lịch" }).click();
    await expect(minh.getByRole("menuitem", { name: group })).toBeVisible();
    await minh.keyboard.press("Escape");
    // Clean up through the settings (the group list is a user setting).
    await minh.evaluate(async (name) => {
      const cur = (await (await fetch("/api/v1/me/settings")).json()).data;
      cur.calendarGroups = (cur.calendarGroups ?? []).filter((g: { name: string }) => g.name !== name);
      await fetch("/api/v1/me/settings", { method: "PUT", headers: { "Content-Type": "application/json", "X-BlueMail-Csrf": "1" }, body: JSON.stringify(cur) });
    }, group);
    await expectNoHorizontalScroll(minh);
  } finally {
    await minh.close();
    // Undo: stop sharing, remove the link, delete the event.
    await share.getByRole("button", { name: "Ngừng chia sẻ" }).first().click();
    await expect(share.getByText("Chưa chia sẻ với ai.")).toBeVisible();
    await share.getByRole("button", { name: "Gỡ đường dẫn" }).click();
    await page.locator(".ant-modal-confirm").getByRole("button", { name: "Gỡ đường dẫn" }).click(); // it asks first
    await share.getByRole("button", { name: /Close|Đóng/ }).first().click();
    await expect(share).toBeHidden();
    await deleteOpen(page, await openEvent(page, title));
  }
});

test("Forward a meeting, Send updates only to added attendees, and Cancel the meeting tells the guests", async ({ page, browser }) => {
  test.skip(isPhone(page), "the same event dialogs on phones; the guests' mail is checked once");
  const title = `Họp chuyển tiếp ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/calendar");
  await goTo(page, "2027-04-14");
  const dialog = await newEvent(page, title, "2027-04-14 10:00");
  await addGuest(dialog, "minh.jensen@bluemail.test");
  await dialog.getByRole("button", { name: "Lưu" }).click();
  await expect(page.getByText(/Đã lưu sự kiện|Đã gửi lời mời/).first()).toBeVisible();

  // Forward: admin is added to the guests and gets the invitation.
  let view = await openEvent(page, title);
  await view.getByRole("button", { name: "Chuyển tiếp" }).click();
  const fwd = page.getByRole("dialog", { name: "Chuyển tiếp cuộc họp" });
  const to = fwd.getByRole("combobox", { name: "Địa chỉ" });
  await to.fill("admin@bluemail.test");
  await to.press("Enter");
  const forwarded = page.waitForResponse((r) => /\/events\/[^/]+\/forward$/.test(r.url()));
  await fwd.getByRole("button", { name: "Gửi" }).click();
  expect((await forwarded).ok()).toBeTruthy();
  await expect(fwd).toBeHidden();
  await view.getByRole("button", { name: /Close|Đóng/ }).first().click();
  await expect(view).toBeHidden();

  // Only the guest list changes: Outlook asks whom to send the update to.
  view = await openEvent(page, title);
  await view.getByRole("button", { name: "Sửa" }).click();
  const edit = page.getByRole("dialog").filter({ has: page.getByRole("combobox", { name: "Khách mời" }) });
  await addGuest(edit, "aarav.kim@bluemail.test");
  const put = page.waitForResponse((r) => r.url().includes("/api/v1/calendar/events/") && r.request().method() === "PUT");
  await edit.getByRole("button", { name: "Lưu" }).click();
  await expect(page.getByText("Chỉ danh sách khách thay đổi. Gửi cập nhật cho ai?")).toBeVisible();
  await page.getByRole("button", { name: "Chỉ người được thêm hoặc bị xoá" }).click();
  expect((await put).request().postDataJSON().updateOnlyChanged).toBe(true);

  // Cancel: the guests get the cancellation.
  await goTo(page, "2027-04-14");
  await deleteOpen(page, await openEvent(page, title));
  const admin = await other(browser, page, "admin@bluemail.test");
  try {
    // The forwarded invitation, then the cancellation.
    await waitForMail(admin, `Lời mời: ${title}`);
    await waitForMail(admin, `Đã huỷ: ${title}`);
    await expectNoHorizontalScroll(admin);
  } finally {
    await admin.close();
  }
});

test("Answer an invitation without sending a response", async ({ page, browser }) => {
  const title = `Không gửi trả lời ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/calendar");
  await goTo(page, "2027-04-21");
  const dialog = await newEvent(page, title, "2027-04-21 15:00");
  await addGuest(dialog, "minh.jensen@bluemail.test");
  await dialog.getByRole("button", { name: "Lưu" }).click();
  await expect(page.getByText(/Đã lưu sự kiện|Đã gửi lời mời/).first()).toBeVisible();

  const minh = await other(browser, page, "minh.jensen@bluemail.test");
  try {
    await waitForMail(minh, title);
    await minh.locator(".bm-conv-main").first().click();
    const card = minh.getByRole("group", { name: "Lời mời họp" });
    await card.getByLabel("Cách gửi “Có”").locator("button").click();
    const answered = minh.waitForResponse((r) => r.url().includes("/invite/respond"));
    await minh.getByRole("menuitem", { name: "Không gửi trả lời" }).click();
    const body = (await answered).request().postDataJSON() as Record<string, unknown>;
    expect(JSON.stringify(body)).toContain("ACCEPTED");
    expect(body.send === false || body.sendResponse === false || JSON.stringify(body).includes("false")).toBeTruthy();
    await expectNoHorizontalScroll(minh);
  } finally {
    await minh.close();
    await goTo(page, "2027-04-21");
    await deleteOpen(page, await openEvent(page, title));
  }
});
