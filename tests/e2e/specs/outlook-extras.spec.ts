import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag, threadCommand } from "./helpers";

// Outlook features added after the first e2e run (docs/11): list sort, assign task.

test("the inbox can be sorted by sender and the order is kept in the URL", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  await page.getByRole("button", { name: /^Sắp xếp:/ }).click();
  const answer = page.waitForResponse((r) => r.url().includes("/api/v1/mail/conversations") && r.url().includes("sort=from"));
  await page.getByRole("menuitem", { name: "Người gửi (A đến Z)" }).click();
  expect((await answer).ok()).toBeTruthy();
  await expect(page).toHaveURL(/[?&]s=from-asc/);
  await expect(page.getByRole("button", { name: "Sắp xếp: Người gửi (A đến Z)" })).toBeVisible();
  await expectNoHorizontalScroll(page);

  await page.reload();
  await expect(page.getByRole("button", { name: "Sắp xếp: Người gửi (A đến Z)" })).toBeVisible();
});

test("an assigned task completes for the assigner when the assignee completes it", async ({ page, browser }) => {
  const title = `Giao ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/tasks");
  const box = page.getByRole("textbox", { name: "Thêm việc" });
  await box.fill(title);
  await box.press("Enter");
  await page.getByText(title).click();
  await page.getByRole("button", { name: "Giao việc" }).click();
  const dialog = page.getByRole("dialog", { name: "Giao việc" });
  await dialog.getByRole("textbox", { name: "Địa chỉ email đồng nghiệp" }).fill("minh.jensen@bluemail.test");
  const assigned = page.waitForResponse((r) => r.url().includes("/assign") && r.request().method() === "POST");
  await dialog.getByRole("button", { name: /OK|Đồng ý/ }).click();
  expect((await assigned).ok()).toBeTruthy();
  await expect(page.getByText(/^Đã giao cho /).first()).toBeVisible();
  await expectNoHorizontalScroll(page);

  const other = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(other, "minh.jensen@bluemail.test", "/tasks");
  await expect(other.getByText(title)).toBeVisible();
  const done = other.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PATCH");
  await other.getByRole("checkbox", { name: `Hoàn thành: ${title}` }).click();
  expect((await done).ok()).toBeTruthy();
  await other.close();

  await page.getByText("Đã xong", { exact: true }).click();
  await expect(page.getByText(title)).toBeVisible();
});

test("filter To me, the Schedule view and E-mail calendar", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  await page.locator(".bm-list-filter").click();
  const filtered = page.waitForResponse((r) => r.url().includes("/api/v1/mail/conversations") && decodeURIComponent(r.url()).includes("to:me"));
  await page.getByTitle("Gửi cho tôi").click();
  expect((await filtered).ok()).toBeTruthy();
  await expect(page).toHaveURL(/[?&]f=toMe/);

  await page.goto("/calendar");
  await page.getByText("Lịch biểu", { exact: true }).click();
  await expect(page.locator(".bm-cal-agenda > li")).toHaveCount(7);
  await expectNoHorizontalScroll(page);

  await page.getByRole("button", { name: "Gửi lịch qua email" }).click();
  const ics = page.waitForResponse((r) => r.url().includes("/api/v1/calendar/export.ics"));
  await page.getByRole("button", { name: "Tạo thư" }).click();
  expect((await ics).ok()).toBeTruthy();
  await expect(page.getByText(/^calendar\.ics/)).toBeVisible({ timeout: 20_000 });
});

test("a contact can be shared, and a meeting started from a contact", async ({ page }) => {
  const name = `Đối tác ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/contacts");
  try {
    await page.getByRole("button", { name: "Liên hệ mới" }).click();
    await page.getByRole("dialog").getByRole("textbox").first().fill(name);
    await page.getByRole("dialog").locator("input[type=email]").first().fill(`${tag()}@doitac.test`);
    await page.getByRole("dialog").getByRole("button", { name: "Lưu" }).click();
    await expect(page.getByText(name)).toBeVisible();

    await page.getByRole("button", { name: "Quản lý liên hệ" }).click();
    await page.getByRole("menuitem", { name: "Chia sẻ danh bạ" }).click();
    const dialog = page.getByRole("dialog", { name: "Chia sẻ danh bạ của tôi" });
    await dialog.getByRole("textbox", { name: "Địa chỉ email đồng nghiệp" }).fill("minh.jensen@bluemail.test");
    const shared = page.waitForResponse((r) => r.url().endsWith("/api/v1/contacts/shares") && r.request().method() === "PUT");
    await dialog.getByRole("button", { name: "Chia sẻ", exact: true }).click();
    expect((await shared).ok()).toBeTruthy();
    await expect(dialog.getByText("minh.jensen@bluemail.test")).toBeVisible();
    await dialog.getByRole("button", { name: "Đóng", exact: true }).click().catch(() => page.keyboard.press("Escape"));

    await page.getByRole("button", { name: `Họp với ${name}` }).click();
    await expect(page).toHaveURL(/\/calendar/);
    await expect(page.getByRole("dialog", { name: "Sự kiện mới" })).toBeVisible();
  } finally {
    // BUG-136: undo the share and this run's contact (and those of failed runs); a shared address book changes Minh's contacts page.
    await page.evaluate(async () => {
      const send = (method: string, path: string, body?: unknown) => fetch(path, { method, headers: { "Content-Type": "application/json", "X-BlueMail-Csrf": "1" },
        body: body === undefined ? undefined : JSON.stringify(body) });
      await send("PUT", "/api/v1/contacts/shares", { email: "minh.jensen@bluemail.test", shared: false });
      const found = await (await send("GET", `/api/v1/contacts?page=1&pageSize=50&other=false&q=${encodeURIComponent("Đối tác")}`)).json() as
        { data: { items: { id: string; displayName: string }[] } };
      const ours = found.data.items.filter((c) => /^Đối tác [a-z0-9]{1,6}$/.test(c.displayName)).map((c) => c.id);
      if (ours.length > 0) await send("POST", "/api/v1/contacts/delete", { ids: ours });
    });
  }
});

test("high importance with a read receipt: the reader sees it and the sender gets the receipt", async ({ page, browser }) => {
  const subject = `Gấp ${tag()} duyệt hợp đồng`;
  await signIn(page, "minh.jensen@bluemail.test");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill("emma.smith@bluemail.test");
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Chị duyệt giúp em trong hôm nay.");
  await page.getByRole("button", { name: "Tùy chọn thư" }).click();
  // The options menu stays open while choosing (several can be on), like Outlook's.
  await page.getByRole("menuitem", { name: /Mức quan trọng cao/ }).click();
  await page.getByRole("menuitem", { name: /Yêu cầu xác nhận đã đọc/ }).click();
  await page.keyboard.press("Escape");
  await expectNoHorizontalScroll(page);
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);

  // hoa: "!" in the list, the note and the request in the message; she sends the receipt.
  const reader = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(reader, "emma.smith@bluemail.test");
  const row = reader.locator(".bm-conv", { hasText: subject });
  await expect(async () => {
    await reader.reload();
    await expect(row).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
  await expect(row.getByRole("img", { name: "Quan trọng cao" })).toBeVisible();
  await row.locator(".bm-conv-main").click();
  await expect(reader.getByText("Thư này được gửi với mức quan trọng cao.")).toBeVisible();
  await expect(reader.getByText("Người gửi yêu cầu xác nhận đã đọc (minh.jensen@bluemail.test).")).toBeVisible();
  await expect(reader.locator(".bm-msg iframe, .bm-msg-text").first()).toBeVisible();
  await expectNoHorizontalScroll(reader);
  await reader.screenshot({ path: `out/read-receipt-${reader.viewportSize()?.width}.png` });
  const answered = reader.waitForResponse((r) => r.url().includes("/read-receipt") && r.request().method() === "POST");
  await reader.getByRole("button", { name: "Gửi xác nhận" }).click();
  expect((await answered).ok()).toBeTruthy();
  await expect(reader.getByText(/Người gửi yêu cầu xác nhận đã đọc/)).toHaveCount(0);
  await reader.close();

  // minh gets "Đã đọc: …" (hoa's language) in the inbox.
  await expect(async () => {
    await page.goto("/mail/inbox");
    await expect(page.locator(".bm-conv-main", { hasText: `Đã đọc: ${subject}` })).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
});

test("pin a conversation, mark all as read and My Day beside mail", async ({ page, browser }) => {
  const subject = `Ghim ${tag()} kế hoạch quý`;
  await signIn(page, "minh.jensen@bluemail.test");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill("emma.smith@bluemail.test");
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Kế hoạch quý tới.");
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);

  const reader = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  await signIn(reader, "emma.smith@bluemail.test");
  const row = reader.locator(".bm-conv", { hasText: subject });
  await expect(async () => {
    await reader.reload();
    await expect(row).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });

  // Mark all as read: a background job over every unread conversation of the folder.
  const job = reader.waitForResponse((r) => r.url().includes("/api/v1/mail/bulk-jobs") && r.request().method() === "POST");
  await reader.getByRole("button", { name: "Đánh dấu tất cả là đã đọc" }).click();
  expect((await job).ok()).toBeTruthy();
  await expect(reader.locator(".bm-conv.bm-unread", { hasText: subject })).toHaveCount(0, { timeout: 30_000 });

  // Pin (row hover actions; phones have no hover: from the open message): the conversation moves into "Đã ghim" at the top.
  const pinned = reader.waitForResponse((r) => r.url().includes("/api/v1/mail/actions") && r.request().postData()?.includes('"pin"') === true);
  if (isPhone(reader)) {
    await row.locator(".bm-conv-main").click();
    await reader.locator(".bm-thread").getByRole("button", { name: "Ghim", exact: true }).click();
    expect((await pinned).ok()).toBeTruthy();
    await reader.locator(".bm-thread").getByRole("button", { name: "Quay lại danh sách" }).click();
  } else {
    await row.hover();
    await row.getByRole("button", { name: "Ghim", exact: true }).click();
    expect((await pinned).ok()).toBeTruthy();
  }
  await expect(reader.getByRole("heading", { name: "Đã ghim" })).toBeVisible();
  await expect(reader.locator(".bm-conv", { hasText: subject }).getByLabel("Đã ghim")).toBeVisible();
  await expectNoHorizontalScroll(reader);
  await reader.screenshot({ path: `out/pin-${reader.viewportSize()?.width}.png` });

  // Unpin from the open message.
  await reader.locator(".bm-conv", { hasText: subject }).locator(".bm-conv-main").click();
  const unpinned = reader.waitForResponse((r) => r.url().includes("/api/v1/mail/actions") && r.request().postData()?.includes('"unpin"') === true);
  await threadCommand(reader, "Bỏ ghim").click();
  expect((await unpinned).ok()).toBeTruthy();

  // My Day: today's calendar and the to-do list in a pane beside mail.
  const todo = `Việc ${tag()}`;
  await reader.getByRole("button", { name: "Ngày của tôi" }).click();
  const pane = reader.locator(".bm-myday");
  await expect(pane.getByText("Ngày của tôi")).toBeVisible();
  await pane.getByText("Việc cần làm", { exact: true }).click();
  const created = reader.waitForResponse((r) => r.url().endsWith("/api/v1/tasks") && r.request().method() === "POST");
  await pane.getByRole("textbox", { name: "Thêm việc" }).fill(todo);
  await pane.getByRole("textbox", { name: "Thêm việc" }).press("Enter");
  expect((await created).ok()).toBeTruthy();
  await expect(pane.getByText(todo)).toBeVisible();
  await expectNoHorizontalScroll(reader);
  await reader.screenshot({ path: `out/myday-${reader.viewportSize()?.width}.png` });
  await pane.getByText("Lịch", { exact: true }).click();
  await expect(pane.locator(".bm-myday-nav")).toBeVisible();
  await reader.close();
});

test("@mention in the message adds the person to To", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  await openCompose(page);
  await page.getByPlaceholder("Tiêu đề").fill(`Nhắc ${tag()}`);
  const body = page.locator(".ProseMirror").first();
  await body.click();
  await page.keyboard.type("Nhờ @emma");
  const list = page.getByRole("listbox", { name: "Người được nhắc tới" });
  await expect(list.getByRole("option").first()).toBeVisible();
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `out/mention-${page.viewportSize()?.width}.png` });
  await page.keyboard.press("Enter");
  await expect(list).toHaveCount(0);
  await expect(body.locator('a[href="mailto:emma.smith@bluemail.test"]')).toHaveText(/^@/);
  await expect(page.locator(".bm-compose").getByText("emma.smith@bluemail.test").or(page.locator(".bm-compose").getByText("Emma Smith")).first()).toBeVisible();
  await page.keyboard.type("xem giúp em.");
});

test("jump to a date shows that day and earlier, kept in the URL", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  const listed = page.waitForResponse((r) => r.url().includes("/api/v1/mail/conversations") && decodeURIComponent(r.url()).includes("before:2026-11-25"));
  await page.goto("/mail/inbox?j=2026-11-24");
  expect((await listed).ok()).toBeTruthy();
  const chip = page.locator(".bm-jump .ant-tag");
  await expect(chip).toContainText("trở về trước");
  await expect(page.getByRole("button", { name: "Đi tới ngày" }).or(page.getByPlaceholder("Đi tới ngày")).or(page.locator(".bm-jump .ant-picker")).first()).toBeVisible();
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `out/jump-${page.viewportSize()?.width}.png` });
  await chip.locator(".ant-tag-close-icon").click();
  await expect(page).not.toHaveURL(/[?&]j=/);
});

test("ribbon: flag with a due date, and the File tab", async ({ page }) => {
  test.skip(isPhone(page), "phones have no ribbon (Outlook mobile)");
  await signIn(page, "minh.jensen@bluemail.test");
  const ribbon = page.getByRole("region", { name: "Thanh lệnh" });
  await expect(ribbon.getByRole("button", { name: "Xoá", exact: true })).toBeDisabled();
  await page.locator(".bm-conv-main").first().click();
  await expect(ribbon.getByRole("button", { name: "Xoá", exact: true })).toBeEnabled();
  await ribbon.getByRole("button", { name: "Gắn cờ" }).click();
  const task = page.waitForResponse((r) => r.url().endsWith("/api/v1/tasks") && r.request().method() === "POST");
  await page.getByRole("menuitem", { name: "Ngày mai" }).click();
  expect((await task).ok()).toBeTruthy();
  await expect(page.getByText("Đã gắn cờ và thêm vào Việc cần làm.")).toBeVisible();

  await ribbon.getByRole("tab", { name: "Tệp" }).click();
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `out/ribbon-file-${page.viewportSize()?.width}.png` });
  await ribbon.getByRole("button", { name: "Trả lời tự động" }).click();
  await expect(page).toHaveURL(/\/settings\/vacation/);
});

test("customize the quick actions shown on the message list", async ({ page }) => {
  test.skip(isPhone(page), "hover actions need a pointer");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  const group = page.locator("#hover-actions");
  const read = group.getByLabel("Đánh dấu đã đọc/chưa đọc");
  const flag = group.getByLabel("Gắn cờ");
  const saved = () => page.waitForResponse((r) => r.url().includes("/api/v1/me/settings") && r.request().method() === "PATCH");
  // Leftovers of a run stopped halfway (four actions chosen locks the other boxes): back to the defaults first.
  await expect(read).toBeVisible();
  let s: ReturnType<typeof saved>;
  if (await flag.isChecked()) {
    s = saved();
    await flag.click();
    expect((await s).ok()).toBeTruthy();
  }
  if (!(await read.isChecked())) {
    s = saved();
    await read.click();
    expect((await s).ok()).toBeTruthy();
  }

  s = saved();
  await read.click();
  expect((await s).ok()).toBeTruthy();
  s = saved();
  await flag.click();
  expect((await s).ok()).toBeTruthy();

  await page.goto("/mail/inbox");
  const row = page.locator(".bm-conv").first();
  await row.hover();
  await expect(row.getByRole("button", { name: /^(Gắn cờ|Bỏ cờ)$/ })).toBeVisible();
  await expect(row.getByRole("button", { name: /^Đánh dấu là (đã|chưa) đọc$/ })).toHaveCount(0);
  await page.screenshot({ path: `out/hover-actions-${page.viewportSize()?.width}.png` });

  // Back to the defaults.
  await page.goto("/settings");
  s = saved();
  await flag.click();
  expect((await s).ok()).toBeTruthy();
  s = saved();
  await read.click();
  expect((await s).ok()).toBeTruthy();
});

test("right-click menu on a conversation, as Outlook", async ({ page }) => {
  test.skip(isPhone(page), "no right click on phones");
  await signIn(page, "emma.smith@bluemail.test");
  const row = page.locator(".bm-conv").first();
  await row.click({ button: "right" });
  const menu = page.locator(".bm-ctx-menu .ant-dropdown-menu").first();
  for (const item of ["Trả lời", "Chuyển tiếp", "Di chuyển", "Sao chép tới", "Phân loại", "Tạm ẩn", "Đặt thao tác nhanh", "Tìm liên quan"]) {
    await expect(menu.getByText(item, { exact: true })).toBeVisible();
  }
  await page.screenshot({ path: `out/context-menu-${page.viewportSize()?.width}.png` });
  await menu.getByText("Tìm liên quan", { exact: true }).hover();
  await page.getByRole("menuitem", { name: "Thư từ người gửi này" }).click();
  await expect(page).toHaveURL(/\/mail\/search\?q=from%3A/);
});

test("Rules > create a rule from a conversation opens the filter with the sender", async ({ page }) => {
  test.skip(isPhone(page), "no right click on phones");
  await signIn(page, "emma.smith@bluemail.test");
  await page.locator(".bm-conv").first().click({ button: "right" });
  const menu = page.locator(".bm-ctx-menu .ant-dropdown-menu").first();
  await menu.getByText("Quy tắc", { exact: true }).hover();
  await page.getByRole("menuitem", { name: /^Tạo quy tắc cho thư từ / }).click();
  await expect(page).toHaveURL(/\/settings\/filters/);
  await expect(page.getByRole("dialog").getByText(/from:\S+@/).or(page.getByRole("dialog").locator("input[value^='from:'], textarea"))).not.toHaveCount(0);
  await page.screenshot({ path: `out/create-rule-${page.viewportSize()?.width}.png` });
});

test("mark as read: 'don't mark automatically' keeps an opened conversation unread", async ({ page }) => {
  test.skip(isPhone(page), "uses the right-click menu");
  await signIn(page, "minh.jensen@bluemail.test", "/settings");
  const choose = async (label: string) => {
    await page.getByRole("tab", { name: "Giao diện" }).click();
    const radio = page.getByRole("radio", { name: label });
    if (await radio.isChecked()) return; // already the choice (an earlier run)
    const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
    await radio.click();
    expect((await saved).ok()).toBeTruthy();
  };
  await choose("Không tự động đánh dấu đã đọc");
  await page.goto("/mail/inbox");
  const row = page.locator(".bm-conv").first();
  await row.click({ button: "right" });
  // The menu offers "mark unread" only when the conversation is read.
  const unreadItem = page.getByRole("menuitem", { name: "Đánh dấu là chưa đọc" });
  await page.getByRole("menuitem").first().waitFor();
  if (await unreadItem.count()) await unreadItem.click();
  else await page.keyboard.press("Escape");
  await expect(row).toHaveClass(/bm-unread/);
  await row.locator(".bm-conv-main").click();
  await page.waitForTimeout(2000);
  await page.reload();
  await expect(page.locator(".bm-conv").first()).toHaveClass(/bm-unread/);

  // Back to Outlook's default: opening marks it read.
  await page.goto("/settings");
  await choose("Khi mở hội thoại");
  await page.goto("/mail/inbox");
  await page.locator(".bm-conv").first().locator(".bm-conv-main").click();
  await expect(page.locator(".bm-conv").first()).not.toHaveClass(/bm-unread/);
});

test("conversation order: newest message on top, as Outlook", async ({ page }) => {
  test.skip(isPhone(page), "same reading pane on phones");
  await signIn(page, "emma.smith@bluemail.test", "/settings");
  const pick = async (label: string) => {
    const radio = page.getByRole("radio", { name: label });
    if (await radio.isChecked()) return;
    const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
    await radio.click();
    expect((await saved).ok()).toBeTruthy();
  };
  await pick("Mới nhất trên cùng");
  // A voting conversation: the request, then minh's vote.
  await page.goto(`/mail/search?q=${encodeURIComponent('subject:"Đồng ý: Bỏ phiếu"')}`);
  // voting.spec.ts makes this conversation (it runs later in a first run on a fresh database).
  await expect(page.locator(".bm-conv-main").first(), "a voting conversation from voting.spec.ts").toBeVisible();
  await page.locator(".bm-conv-main").first().click();
  // The vote (minh, newest) comes before the request (hoa).
  await expect(page.locator(".bm-msg, .bm-msg-collapsed").first()).toContainText("Minh Jensen");
  await page.goto("/settings");
  await pick("Cũ nhất trên cùng");
  await page.goto(`/mail/search?q=${encodeURIComponent('subject:"Đồng ý: Bỏ phiếu"')}`);
  await page.locator(".bm-conv-main").first().click();
  await expect(page.locator(".bm-msg, .bm-msg-collapsed").first()).toContainText("Emma Smith");
});

test("safe senders: add from a message and manage the list", async ({ page }) => {
  test.skip(isPhone(page), "same pages on phones");
  await signIn(page, "emma.smith@bluemail.test");
  await page.locator(".bm-conv-main").first().click();
  const sender = await page.locator(".bm-msg").last().locator(".bm-msg-from .bm-muted").innerText().catch(() => "");
  await page.locator(".bm-msg").last().getByRole("button", { name: "Thêm" }).click();
  const item = page.getByRole("menuitem", { name: /^Không bao giờ chặn (?!tên miền)/ });
  test.skip((await item.count()) === 0, "the first conversation is hoa's own mail");
  await expect(page.getByRole("menuitem", { name: /^Không bao giờ chặn tên miền @/ })).toBeVisible();
  await page.screenshot({ path: `out/safe-menu-${page.viewportSize()?.width}.png` });
  const added = page.waitForResponse((r) => r.url().endsWith("/api/v1/mail/safe-senders") && r.request().method() === "POST");
  await item.click();
  expect((await added).ok()).toBeTruthy();
  await expect(page.getByText(/đã là người gửi an toàn/)).toBeVisible();

  // Ribbon "Báo cáo" > "Tùy chọn thư rác…" opens the safe senders list (Outlook Junk E-mail Options).
  await page.getByRole("button", { name: "Báo cáo" }).click();
  await page.getByRole("menuitem", { name: "Tùy chọn thư rác…" }).click();
  await expect(page.getByRole("tab", { name: "Người gửi an toàn", selected: true })).toBeVisible();
  const address = sender.replace(/[<>]/g, "").trim();
  const row = page.locator(".ant-list-item", { hasText: address });
  await expect(row).toBeVisible();
  // Outlook's two options under the list; saving one writes the user settings.
  const people = page.getByRole("checkbox", { name: "Tin cả thư từ những người tôi đã gửi thư" });
  await expect(page.getByRole("checkbox", { name: "Tin cả thư từ người trong danh bạ của tôi" })).toBeChecked();
  const wasOn = await people.isChecked();
  const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  await people.click();
  expect((await saved).ok()).toBeTruthy();
  await expect(people).toBeChecked({ checked: !wasOn });
  await page.waitForTimeout(400); // the checkbox animation, for the picture only
  await page.screenshot({ path: `out/safe-senders-${page.viewportSize()?.width}.png` });
  const back = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
  await people.click();
  await back;
  await row.getByRole("button", { name: `Bỏ ${address} khỏi người gửi an toàn` }).click();
  await expect(row).toHaveCount(0);
});
