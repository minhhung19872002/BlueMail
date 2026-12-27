import { expect, test, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, openCompose, signIn, tag, threadCommand } from "./helpers";

// docs/11 audit, batch 2 (2026-12-08): contacts and To Do rows marked ✅ that no test drove yet. Each test removes what it adds.

async function call<T>(page: Page, method: string, path: string, body?: unknown): Promise<T> {
  return page.evaluate(async ({ method, path, body }) => {
    const r = await fetch(path, { method, headers: { "Content-Type": "application/json", "X-BlueMail-Csrf": "1" }, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await r.text();
    if (!r.ok) throw new Error(`${method} ${path}: ${r.status} ${text}`);
    return (text ? JSON.parse(text).data : null) as T;
  }, { method, path, body });
}

type Contact = { id: string; displayName: string; nickname: string | null; manager: string | null; anniversary: string | null; emails: { value: string }[] };
const findContacts = async (page: Page, q: string) =>
  (await call<{ items: Contact[] }>(page, "GET", `/api/v1/contacts?q=${encodeURIComponent(q)}`)).items;

async function sendToSelf(page: Page, subject: string): Promise<void> {
  const me = await call<{ email: string }>(page, "GET", "/api/v1/me");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill(me.email);
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Việc từ thư.");
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);
  await expect(async () => {
    await page.goto("/mail/inbox");
    await expect(page.locator(".bm-conv", { hasText: subject })).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
}

test("Address Book: search the organisation directory and write to a colleague", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test", "/contacts");
  await page.getByRole("tab", { name: "Danh bạ tổ chức" }).click();
  const search = page.getByRole("searchbox", { name: "Tìm trong tổ chức" }).or(page.getByRole("textbox", { name: "Tìm trong tổ chức" })).first();
  const loaded = page.waitForResponse((r) => r.url().includes("/api/v1/contacts/directory"));
  await search.fill("emma");
  await search.press("Enter");
  await loaded;
  const row = page.locator(".ant-list-item", { hasText: "emma.smith@bluemail.test" }).first();
  await expect(row).toBeVisible();
  await expectNoHorizontalScroll(page);
  await row.getByRole("button", { name: /^Viết thư cho / }).click();
  await expect(page.locator(".bm-rcpt-chips").last().getByText(/emma\.smith@bluemail\.test|Emma/i).first()).toBeVisible();
  await page.getByRole("button", { name: "Huỷ thư nháp" }).last().click();
});

test("vCard import with nickname, manager and anniversary; export; merge duplicates", async ({ page }) => {
  const t = tag();
  const name = `Liên hệ vCard ${t}`;
  const email = `vcard-${t}@example.test`;
  await signIn(page, "minh.jensen@bluemail.test", "/contacts");
  const vcf = ["BEGIN:VCARD", "VERSION:4.0", `FN:${name}`, `EMAIL:${email}`, "NICKNAME:Bé Ba", "X-MS-MANAGER:Chị Hai",
    "ANNIVERSARY:20150620", "END:VCARD", ""].join("\r\n");
  try {
    const chooser = page.waitForEvent("filechooser");
    await page.getByRole("button", { name: "Quản lý liên hệ" }).click();
    await page.getByRole("menuitem", { name: "Nhập (vCard, CSV)" }).click();
    const imported = page.waitForResponse((r) => r.url().includes("/api/v1/contacts/import"));
    await (await chooser).setFiles({ name: "lien-he.vcf", mimeType: "text/vcard", buffer: Buffer.from(vcf, "utf8") });
    expect((await imported).ok()).toBeTruthy();
    await expect(page.getByText(/^Đã thêm 1, gộp 0/)).toBeVisible();
    const [c] = await findContacts(page, email);
    expect(c.displayName).toBe(name);
    expect(c.nickname).toBe("Bé Ba");
    expect(c.manager).toBe("Chị Hai");
    expect(c.anniversary).toBe("2015-06-20");

    // The form shows the Outlook fields.
    await page.goto(`/contacts?q=${encodeURIComponent(email)}`);
    await page.locator(".ant-list-item", { hasText: name }).getByRole("button", { name: "Sửa liên hệ" }).click();
    const dialog = page.getByRole("dialog");
    await expect(dialog.getByRole("textbox", { name: "Tên người quản lý" })).toHaveValue("Chị Hai");
    await expect(dialog.getByRole("textbox", { name: "Biệt danh" })).toHaveValue("Bé Ba");
    await expectNoHorizontalScroll(page);
    await dialog.getByRole("button", { name: /Close|Đóng/ }).first().click();
    await expect(dialog).toBeHidden();

    // Export: the vCard holds the contact.
    await page.getByRole("button", { name: "Quản lý liên hệ" }).click();
    const download = page.waitForEvent("download");
    await page.getByRole("menuitem", { name: "Xuất vCard (.vcf)" }).click();
    const file = await (await download).path();
    const { readFileSync } = await import("node:fs");
    expect(readFileSync(file!, "utf8")).toContain(email);

    // A second contact with the same address: "Merge duplicates" folds it in.
    await call(page, "POST", "/api/v1/contacts", { displayName: name, emails: [{ value: email, label: null }], phones: [], org: null, title: null, notes: null, groupIds: [],
      department: null, website: null, addresses: [], birthday: null, nickname: null, manager: null, anniversary: null });
    expect((await findContacts(page, email)).length).toBe(2);
    const merged = page.waitForResponse((r) => r.url().endsWith("/api/v1/contacts/merge-duplicates"));
    await expect(page.locator(".ant-dropdown:visible")).toHaveCount(0); // the menu closes after a choice (BUG-126)
    await page.getByRole("button", { name: "Quản lý liên hệ" }).click();
    await page.getByRole("menuitem", { name: "Gộp liên hệ trùng" }).click();
    await page.locator(".ant-modal-confirm-btns .ant-btn-dangerous").click(); // it asks first (BUG-656)
    expect((await merged).ok()).toBeTruthy();
    await expect(page.getByText(/^Đã gộp \d+ liên hệ trùng$/)).toBeVisible();
    expect((await findContacts(page, email)).length).toBe(1);
  } finally {
    const left = await findContacts(page, email);
    if (left.length) await call(page, "POST", "/api/v1/contacts/delete", { ids: left.map((x) => x.id) });
  }
});

test("Mail Merge: one personal message per member of a contact group", async ({ page }) => {
  const t = tag();
  const group = `Trộn thư ${t}`;
  const subject = `Trộn thư ${t}`;
  await signIn(page, "minh.jensen@bluemail.test", "/contacts");
  const me = await call<{ email: string }>(page, "GET", "/api/v1/me");
  const groupId = await call<string>(page, "POST", "/api/v1/contacts/groups", { name: group });
  const contactId = await call<string>(page, "POST", "/api/v1/contacts", { displayName: `Minh ${t}`, emails: [{ value: me.email, label: null }], phones: [], org: null,
    title: null, notes: null, groupIds: [groupId], department: null, website: null, addresses: [], birthday: null, nickname: null, manager: null, anniversary: null });
  try {
    // BUG-136: a colleague's shared address book adds a select above the group one once the shares arrive; wait for both answers.
    const loaded = (path: string) => page.waitForResponse((r) => new URL(r.url()).pathname === path && r.request().method() === "GET");
    const answers = Promise.all([loaded("/api/v1/contacts/shares"), loaded("/api/v1/contacts/groups")]);
    await page.reload();
    await answers;
    await page.getByRole("combobox", { name: "Nhóm" }).click({ force: true });
    await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: group }).click();
    await page.getByRole("button", { name: "Trộn thư" }).click();
    const dialog = page.getByRole("dialog", { name: `Trộn thư gửi nhóm ${group}` });
    await dialog.getByRole("textbox", { name: "Tiêu đề" }).fill(subject);
    await dialog.getByRole("textbox", { name: "Nội dung" }).fill("Chào {{name}}, thư riêng cho {{email}}.");
    await expectNoHorizontalScroll(page);
    await dialog.getByRole("button", { name: "Gửi 1 thư" }).click();
    await expect(page.getByText("Đã gửi 1 thư.")).toBeVisible({ timeout: 60_000 });
    await expect(async () => {
      await page.goto("/mail/inbox");
      await expect(page.locator(".bm-conv", { hasText: subject })).toHaveCount(1, { timeout: 3_000 });
    }).toPass({ timeout: 90_000, intervals: [3_000] });
    await page.locator(".bm-conv", { hasText: subject }).locator(".bm-conv-main").click();
    // The body is in the message frame.
    await expect(page.locator(".bm-msg").last().frameLocator("iframe").locator("body")).toContainText(`Chào Minh, thư riêng cho ${me.email}.`);
    await threadCommand(page, "Xoá").click();
  } finally {
    await call(page, "POST", "/api/v1/contacts/delete", { ids: [contactId] });
    await call(page, "DELETE", `/api/v1/contacts/groups/${groupId}`);
  }
});

test("Contact groups: new group, add a contact to it, filter by it, delete it", async ({ page }) => {
  const t = tag();
  const group = `Nhóm ${t}`;
  const name = `Thành viên ${t}`;
  await signIn(page, "minh.jensen@bluemail.test", "/contacts");
  // Leftovers of a failed run: groups and members named by this test.
  for (const g of await call<{ id: string; name: string }[]>(page, "GET", "/api/v1/contacts/groups"))
    if (/^(Nhóm|Trộn thư) [0-9a-z]{1,6}$/.test(g.name)) await call(page, "DELETE", `/api/v1/contacts/groups/${g.id}`);
  const stale = (await call<{ items: { id: string; displayName: string }[] }>(page, "GET", `/api/v1/contacts?q=${encodeURIComponent("Thành viên")}`)).items
    .filter((c) => /^Thành viên [0-9a-z]{1,6}$/.test(c.displayName));
  if (stale.length) await call(page, "POST", "/api/v1/contacts/delete", { ids: stale.map((c) => c.id) });
  const contactId = await call<string>(page, "POST", "/api/v1/contacts", { displayName: name, emails: [{ value: `nhom-${t}@example.test`, label: null }], phones: [],
    org: null, title: null, notes: null, groupIds: [], department: null, website: null, addresses: [], birthday: null, nickname: null, manager: null, anniversary: null });
  const findGroup = async () => (await call<{ id: string; name: string; members: number }[]>(page, "GET", "/api/v1/contacts/groups")).find((g) => g.name === group);
  try {
    const loaded = (path: string) => page.waitForResponse((r) => new URL(r.url()).pathname === path && r.request().method() === "GET");
    const answers = Promise.all([loaded("/api/v1/contacts/shares"), loaded("/api/v1/contacts/groups")]);
    await page.reload();
    await answers;

    // New group.
    await page.getByRole("button", { name: "Nhóm mới" }).click();
    await page.getByRole("textbox", { name: "Tên nhóm" }).fill(group);
    const created = page.waitForResponse((r) => new URL(r.url()).pathname === "/api/v1/contacts/groups" && r.request().method() === "POST");
    await page.getByRole("dialog").getByRole("button", { name: /OK|Đồng ý/ }).last().click();
    expect((await created).ok()).toBeTruthy();
    const made = await findGroup();
    expect(made?.members).toBe(0);

    // Add the contact to it from the contact form.
    await page.goto(`/contacts?q=${encodeURIComponent(name)}`);
    await page.locator(".ant-list-item", { hasText: name }).getByRole("button", { name: "Sửa liên hệ" }).click();
    const dialog = page.getByRole("dialog", { name: "Sửa liên hệ" });
    const groupSelect = dialog.getByRole("combobox", { name: "Nhóm" });
    const groupOption = page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: group });
    await groupSelect.scrollIntoViewIfNeeded();
    await expect(async () => {
      if (!(await groupOption.isVisible())) await groupSelect.click({ force: true });
      await expect(groupOption).toBeVisible({ timeout: 2_000 });
    }).toPass({ timeout: 20_000 });
    await groupOption.click();
    await expectNoHorizontalScroll(page);
    await dialog.locator(".ant-modal-title").click(); // the menu stays open for more groups, and a long one covers the buttons
    await expect(groupOption).toBeHidden();
    const saved = page.waitForResponse((r) => new URL(r.url()).pathname === `/api/v1/contacts/${contactId}` && r.request().method() === "PUT");
    await dialog.locator(".ant-modal-footer .ant-btn-primary").click();
    expect((await saved).request().postDataJSON().groupIds).toEqual([made!.id]);
    await expect(dialog).toBeHidden();

    // Filter by the group: only its member, with the group's tag; the option shows the count.
    await page.goto("/contacts");
    await page.getByRole("combobox", { name: "Nhóm" }).click({ force: true });
    const filtered = page.waitForResponse((r) => new URL(r.url()).pathname === "/api/v1/contacts" && new URL(r.url()).searchParams.get("groupId") === made!.id);
    await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: `${group} (1)` }).click();
    await filtered;
    const rows = page.locator(".ant-list-item");
    await expect(rows).toHaveCount(1);
    await expect(rows.first()).toContainText(name);
    await expect(rows.first().locator(".ant-tag", { hasText: group })).toBeVisible();
    await expectNoHorizontalScroll(page);

    // Delete the group: the contact stays, without the group.
    await page.getByRole("button", { name: "Xoá nhóm" }).click();
    const removed = page.waitForResponse((r) => new URL(r.url()).pathname === `/api/v1/contacts/groups/${made!.id}` && r.request().method() === "DELETE");
    await page.getByRole("dialog").getByRole("button", { name: /OK|Đồng ý/ }).last().click();
    expect((await removed).ok()).toBeTruthy();
    expect(await findGroup()).toBeUndefined();
    const [left] = (await call<{ items: { id: string; groupIds: string[] }[] }>(page, "GET", `/api/v1/contacts?q=${encodeURIComponent(name)}`)).items;
    expect(left.id).toBe(contactId);
    expect(left.groupIds).toEqual([]);
  } finally {
    await call(page, "POST", "/api/v1/contacts/delete", { ids: [contactId] });
    const g = await findGroup();
    if (g) await call(page, "DELETE", `/api/v1/contacts/groups/${g.id}`);
  }
});

test("Tasks: important, colour category, the Important list, and a task made from a message that opens it again", async ({ page }) => {
  const subject = `Việc từ thư ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await sendToSelf(page, subject);
  await page.locator(".bm-conv", { hasText: subject }).locator(".bm-conv-main").click();
  await page.locator(".bm-msg").last().getByRole("button", { name: "Thêm" }).click();
  const made = page.waitForResponse((r) => r.url().includes("/api/v1/tasks") && r.request().method() === "POST");
  await page.getByRole("menuitem", { name: "Thêm vào Việc cần làm" }).click();
  expect((await made).ok()).toBeTruthy();
  await expect(page.getByText("Đã thêm vào Việc cần làm.")).toBeVisible();

  await page.goto("/tasks");
  const item = page.locator("li.bm-task", { hasText: subject });
  await expect(item.getByText("Từ thư", { exact: true })).toBeVisible();
  const starred = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PATCH");
  await item.getByRole("button", { name: "Đánh dấu quan trọng" }).click();
  expect((await starred).ok()).toBeTruthy();
  await page.locator(".bm-tasks-views").getByText("Quan trọng", { exact: true }).click();
  await expect(item).toHaveCount(1);
  await page.locator(".bm-tasks-views").getByText("Việc của tôi", { exact: true }).click();

  await item.locator(".bm-task-main").click();
  const drawer = page.getByRole("dialog", { name: "Việc" });
  const category = drawer.getByRole("combobox", { name: "Nhóm màu" });
  await category.scrollIntoViewIfNeeded();
  await category.click({ force: true });
  await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Xanh lá" }).click();
  const saved = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PATCH");
  await drawer.getByRole("button", { name: "Lưu" }).click();
  expect((await saved).request().postDataJSON().category).toBe("green");
  await expect(item.getByLabel("Xanh lá")).toBeVisible();
  await expectNoHorizontalScroll(page);

  await item.locator(".bm-task-main").click();
  await drawer.getByRole("button", { name: "Mở thư" }).click();
  await expect(page.locator("#bm-thread-subject")).toHaveText(subject);

  // Clean up: the task and the message.
  await page.goto("/tasks");
  await item.locator(".bm-task-main").click();
  await drawer.getByRole("button", { name: "Xoá việc" }).click();
  const removed = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "DELETE");
  await page.getByRole("dialog").getByRole("button", { name: /OK|Đồng ý/ }).last().click();
  expect((await removed).ok()).toBeTruthy();
});

test("To Do shows flagged mail; completing it there removes the flag", async ({ page }) => {
  const subject = `Thư gắn cờ ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await sendToSelf(page, subject);
  const conv = await call<{ items: { threadId: string }[] }>(page, "GET", `/api/v1/mail/conversations?view=all&q=${encodeURIComponent(`subject:"${subject}"`)}`);
  await call(page, "POST", "/api/v1/mail/actions", { action: "star", threadIds: conv.items.map((c) => c.threadId) });
  await page.goto("/tasks");
  await page.locator(".bm-tasks-views").getByText("Thư gắn cờ", { exact: true }).click();
  // Mail to oneself is two conversations (the Sent copy and the Inbox copy), both flagged here.
  const item = page.locator("li.bm-task", { hasText: subject });
  await expect(item).toHaveCount(conv.items.length);
  await expectNoHorizontalScroll(page);
  for (let left = conv.items.length; left > 0; left--) {
    const unstarred = page.waitForResponse((r) => r.url().endsWith("/api/v1/mail/actions") && (r.request().postData() ?? "").includes("unstar"));
    await item.first().getByRole("checkbox").click();
    expect((await unstarred).ok()).toBeTruthy();
    await expect(item).toHaveCount(left - 1);
  }
  await call(page, "POST", "/api/v1/mail/actions", { action: "trash", threadIds: conv.items.map((c) => c.threadId) });
});
