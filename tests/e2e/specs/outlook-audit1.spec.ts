import { expect, test, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag, threadCommand } from "./helpers";

// docs/11 audit (2026-12-07): rows that had no test at all. Each test drives the feature through the UI and undoes what it changes.

/** Calls the API with the page's session (setup and clean-up only; the feature itself is driven through the UI). */
async function call<T>(page: Page, method: string, path: string, body?: unknown): Promise<T> {
  return page.evaluate(async ({ method, path, body }) => {
    const r = await fetch(path, { method, headers: { "Content-Type": "application/json", "X-BlueMail-Csrf": "1" }, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await r.text();
    if (!r.ok) throw new Error(`${method} ${path}: ${r.status} ${text}`);
    return (text ? JSON.parse(text).data : null) as T;
  }, { method, path, body });
}

/** Changes some settings: the endpoint takes the whole settings object. */
async function patchSettings(page: Page, patch: Record<string, unknown>): Promise<void> {
  const current = await call<Record<string, unknown>>(page, "GET", "/api/v1/me/settings");
  await call(page, "PUT", "/api/v1/me/settings", { ...current, ...patch });
}

/** Sends a message with two small files to the signed-in person, through the compose window, and opens it. */
async function mailWithTwoFiles(page: Page, subject: string): Promise<void> {
  const me = await call<{ email: string }>(page, "GET", "/api/v1/me");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill(me.email);
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Hai tệp kèm theo, xem trước trong danh sách.");
  for (const n of [1, 2]) {
    const chooser = page.waitForEvent("filechooser");
    await page.getByRole("button", { name: "Đính kèm tệp" }).click();
    await (await chooser).setFiles({ name: `tep-${n}.txt`, mimeType: "text/plain", buffer: Buffer.from(`Tệp số ${n}`, "utf8") });
    // The uploaded file's chip (BUG-135: the uploading row of a 12-byte file may be gone before it is looked at).
    await expect(page.locator(".bm-compose-atts .ant-tag", { hasText: `tep-${n}.txt` })).toBeVisible();
  }
  await expect(page.locator(".ant-modal, .bm-compose").getByRole("progressbar")).toHaveCount(0);
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);
  await expect(async () => {
    await page.goto("/mail/inbox");
    await expect(page.locator(".bm-conv", { hasText: subject })).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
}

test("reading pane on the right, below the list, or off (View tab)", async ({ page }) => {
  test.skip(isPhone(page), "phones show the list or the message, never both");
  await signIn(page, "minh.jensen@bluemail.test");
  const ribbon = page.getByRole("region", { name: "Thanh lệnh" });
  const choose = async (name: string, value: string) => {
    await ribbon.getByRole("tab", { name: "Xem" }).click();
    await ribbon.getByRole("button", { name: "Ngăn đọc" }).click();
    const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
    await page.getByRole("menuitem", { name }).click();
    expect((await saved).request().postDataJSON().readingPane).toBe(value);
  };
  try {
    await choose("Bên dưới hộp thư", "BELOW");
    await expect(page.locator(".bm-split-below")).toBeVisible();
    await page.locator(".bm-conv-main").first().click();
    await expect(page.locator(".bm-split-below .bm-split-reader #bm-thread-subject")).toBeVisible();
    await expectNoHorizontalScroll(page);
    // A folder with its name over the list: the name took the list's row and the message opened below the window (BUG-1016).
    await page.goto("/mail/all");
    await page.locator(".bm-conv-main").first().click();
    const subject = page.locator(".bm-split-below .bm-split-reader #bm-thread-subject");
    await expect(subject).toBeInViewport();
    const [heading, list] = [await page.locator("#mailbox-title").boundingBox(), await page.locator(".bm-split-list").boundingBox()];
    expect(list!.y - (heading!.y + heading!.height)).toBeLessThan(24);

    await choose("Không chia", "NONE");
    await expect(page.locator(".bm-split")).toHaveCount(0);
    await expectNoHorizontalScroll(page);

    await choose("Bên phải hộp thư", "RIGHT");
    await expect(page.locator(".bm-split-right")).toBeVisible();
  } finally {
    await patchSettings(page, { readingPane: "RIGHT" });
  }
});

test("attachments above the text with their total and Download all as .zip; list preview of text and files can be hidden", async ({ page }) => {
  const subject = `Hai tệp ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await mailWithTwoFiles(page, subject);
  const row = page.locator(".bm-conv", { hasText: subject });
  await expect(row.locator(".bm-att-chips")).toContainText("tep-1.txt");
  if (!isPhone(page)) await expect(row.locator(".bm-card-snippet")).toContainText("Hai tệp kèm theo");

  await row.locator(".bm-conv-main").click();
  // The conversation holds the Sent copy and the received one; both show their files.
  const files = page.locator(".bm-attachments").last();
  await expect(files.getByText(/^2 tệp đính kèm \(/)).toBeVisible();
  const zipUrl = await files.getByRole("link", { name: "Tải tất cả" }).getAttribute("href");
  expect(zipUrl).toBeTruthy();
  const zip = await page.request.get(zipUrl!);
  expect(zip.status()).toBe(200);
  expect(zip.headers()["content-type"]).toContain("application/zip");
  expect((await zip.body()).subarray(0, 2).toString("latin1")).toBe("PK");
  await expectNoHorizontalScroll(page);

  // Outlook View > Message preview: both off, then back on.
  try {
    if (isPhone(page)) {
      await page.goto("/settings");
      for (const name of ["Hiện đoạn xem trước trong danh sách thư", "Hiện tệp đính kèm trong danh sách thư"]) {
        const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
        await page.getByRole("checkbox", { name }).click();
        await saved;
      }
      await page.goto("/mail/inbox");
    } else {
      const ribbon = page.getByRole("region", { name: "Thanh lệnh" });
      for (const name of ["Hiện đoạn xem trước trong danh sách thư", "Hiện tệp đính kèm trong danh sách thư"]) {
        await ribbon.getByRole("tab", { name: "Xem" }).click();
        await ribbon.getByRole("button", { name: "Xem trước thư" }).click();
        const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
        await page.getByRole("menuitem", { name }).click();
        await saved;
        await page.keyboard.press("Escape");
      }
    }
    await expect(row.locator(".bm-att-chips")).toHaveCount(0);
    await expect(row.locator(".bm-card-snippet")).toHaveCount(0);
  } finally {
    await patchSettings(page, { previewText: true, previewAttachments: true });
  }
});

test("the app bar switches between Mail, Calendar, To Do and Contacts", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  const go = async (name: string, path: string) => {
    if (isPhone(page)) {
      // Phones: the apps are the first entries of the main menu (keyed by their path; "Lịch" alone also matches "Đã lên lịch").
      await page.getByRole("button", { name: "Menu chính" }).click();
      await page.locator(`li[role=menuitem][data-menu-id$="-${path}"]`).first().click();
    } else {
      await page.getByRole("navigation", { name: "Ứng dụng" }).getByRole("button", { name }).click();
    }
    await expect(page).toHaveURL(new RegExp(path));
    await expectNoHorizontalScroll(page);
  };
  await go("Lịch", "/calendar");
  await go("Việc cần làm", "/tasks");
  await go("Danh bạ", "/contacts");
  if (!isPhone(page)) {
    await go("Thư", "/mail/inbox");
    await expect(page.getByRole("navigation", { name: "Ứng dụng" }).getByRole("button", { name: "Thư" })).toHaveAttribute("aria-current", "page");
  }
});

test("Empty Deleted Items when signing out asks the server to delete Trash forever before signing out", async ({ page, browser }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  // Something in Trash: a message of this test.
  const subject = `Rác ${tag()}`;
  const me = await call<{ email: string }>(page, "GET", "/api/v1/me");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill(me.email);
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Sẽ vào Thùng rác.");
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);
  const row = page.locator(".bm-conv", { hasText: subject });
  await expect(async () => {
    await page.goto("/mail/inbox");
    await expect(row).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
  await row.locator(".bm-conv-main").click();
  const trashed = page.waitForResponse((r) => r.url().includes("/api/v1/mail/") && r.request().method() === "POST" && (r.request().postData() ?? "").includes("trash"));
  await threadCommand(page, "Xoá").click();
  expect((await trashed).ok()).toBeTruthy();
  if (isPhone(page)) await page.goto("/mail/inbox");
  await expect(row).toHaveCount(0);

  await page.goto("/settings");
  const option = page.getByRole("checkbox", { name: "Làm trống Thùng rác khi đăng xuất" });
  try {
    if (!(await option.isChecked())) {
      const saved = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/settings") && r.request().method() === "PATCH");
      await option.click();
      await saved;
    }
    // The job is answered here (a real one would delete the shared dev user's whole Trash): the request is what is checked.
    let job: { action?: string; scopeLabelId?: string } | null = null;
    await page.route("**/api/v1/mail/bulk-jobs", async (route) => {
      job = route.request().postDataJSON();
      await route.fulfill({ json: { success: true, data: { id: "00000000-0000-4000-8000-000000000001" } } });
    });
    const labels = await call<{ labels: { id: string; systemKey: string | null }[] }>(page, "GET", "/api/v1/mail/labels");
    const trash = labels.labels.find((l) => l.systemKey === "TRASH")!;
    await page.getByRole("button", { name: /Tài khoản/ }).click();
    await page.getByRole("menuitem", { name: "Đăng xuất" }).click();
    await expect.poll(() => job, { timeout: 15_000 }).not.toBeNull();
    expect(job).toMatchObject({ action: "deleteForever", scopeLabelId: trash.id });
    await page.waitForURL((u) => u.hostname === "id.blue.test" || u.pathname === "/", { timeout: 30_000 });
  } finally {
    await page.unroute("**/api/v1/mail/bulk-jobs");
    // A fresh page: this one may still be on its way out through BlueID.
    const again = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
    await signIn(again, "minh.jensen@bluemail.test", "/settings");
    await patchSettings(again, { emptyTrashOnSignOut: false });
    await again.close();
  }
});

test("Reply with Meeting opens a new event named like the conversation with its people invited", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  await page.locator(".bm-conv-main").first().click();
  const subject = (await page.locator("#bm-thread-subject").innerText()).replace(/^((re|fwd?|tr|aw|sv)\s*:\s*)+/i, "").trim();
  await page.locator(".bm-thread").getByRole("button", { name: "Thêm", exact: true }).first().click();
  await page.getByRole("menuitem", { name: "Trả lời bằng cuộc họp" }).click();
  await expect(page).toHaveURL(/\/calendar/);
  const dialog = page.getByRole("dialog", { name: "Sự kiện mới" });
  await expect(dialog).toBeVisible();
  await expect(dialog.getByRole("textbox").first()).toHaveValue(subject);
  await expect(dialog.locator(".ant-select-selection-item").first()).toBeVisible();
  await expectNoHorizontalScroll(page);
  await dialog.getByRole("button", { name: /Huỷ|Hủy/ }).click();
});

test("My Templates: save a message as a template and insert it into a new one", async ({ page }) => {
  test.skip(isPhone(page), "the same compose window on phones");
  const name = `Mẫu ${tag()}`;
  await signIn(page, "minh.jensen@bluemail.test");
  await openCompose(page);
  await page.getByPlaceholder("Tiêu đề").fill(name);
  await page.locator(".ProseMirror").first().fill("Kính gửi quý khách, nội dung mẫu " + name);
  await page.getByRole("button", { name: "Mẫu thư" }).click();
  await page.getByRole("menuitem", { name: "Lưu làm mẫu" }).click();
  const saved = page.waitForResponse((r) => r.url().includes("/api/v1/mail/templates") && r.request().method() === "POST");
  await page.getByRole("dialog", { name: "Lưu làm mẫu" }).getByRole("button", { name: /OK|Đồng ý/ }).click();
  expect((await saved).ok()).toBeTruthy();
  let id: string | null = null;
  try {
    const list = await call<{ id: string; name: string }[]>(page, "GET", "/api/v1/mail/templates");
    id = list.find((x) => x.name === name)?.id ?? null;
    expect(id).not.toBeNull();
    await page.getByRole("button", { name: "Huỷ thư nháp" }).first().click();

    await openCompose(page);
    await page.getByRole("button", { name: "Mẫu thư" }).last().click();
    await page.getByRole("menuitem", { name: `Chèn “${name}”` }).click();
    await expect(page.getByPlaceholder("Tiêu đề").last()).toHaveValue(name);
    await expect(page.locator(".ProseMirror").last()).toContainText("nội dung mẫu " + name);
    await expectNoHorizontalScroll(page);
  } finally {
    if (id) await call(page, "DELETE", `/api/v1/mail/templates/${id}`);
  }
});

test("Print calendar prints the shown view", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test", "/calendar");
  await page.evaluate(() => { (window as unknown as { printed: number }).printed = 0; window.print = () => { (window as unknown as { printed: number }).printed++; }; });
  await page.getByRole("button", { name: "In lịch" }).click();
  expect(await page.evaluate(() => (window as unknown as { printed: number }).printed)).toBe(1);
  // The print style keeps the calendar and drops the app chrome.
  await page.emulateMedia({ media: "print" });
  // BUG-121: the app rail and the ribbon (added after the print style) were printed too.
  await expect(page.locator(".bm-app-rail")).toBeHidden();
  await expect(page.locator(".bm-ribbon")).toBeHidden();
  await expect(page.locator(".bm-cal")).toBeVisible();
  await page.emulateMedia({ media: "screen" });
});

test("Add the sender to contacts from the message, and the contact's Emails search", async ({ page }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  // A message from someone outside (the dev sample mail is from doitac.test).
  await page.goto("/mail/search?q=" + encodeURIComponent("from:doitac.test"));
  await page.locator(".bm-conv-main").first().click();
  await page.locator(".bm-msg").last().getByRole("button", { name: "Thêm" }).click();
  const item = page.getByRole("menuitem", { name: /^Thêm .+@.+ vào danh bạ$/ });
  const address = (await item.innerText()).replace(/^Thêm /, "").replace(/ vào danh bạ$/, "").trim();
  const before = await call<{ items: { id: string; emails: { value: string }[] }[] }>(page, "GET", `/api/v1/contacts?q=${encodeURIComponent(address)}`);
  const existed = before.items.some((c) => c.emails.some((e) => e.value.toLowerCase() === address.toLowerCase()));
  await item.click();
  await expect(page.getByText(existed ? `${address} đã có trong danh bạ.` : `Đã thêm ${address} vào danh bạ.`, { exact: false })).toBeVisible();
  const after = await call<{ items: { id: string; displayName: string; emails: { value: string }[] }[] }>(page, "GET", `/api/v1/contacts?q=${encodeURIComponent(address)}`);
  const contact = after.items.find((c) => c.emails.some((e) => e.value.toLowerCase() === address.toLowerCase()));
  expect(contact).toBeTruthy();
  try {
    // Contact card "Emails": the mail exchanged with that address.
    await page.goto("/contacts?q=" + encodeURIComponent(address));
    const search = page.waitForURL(/\/mail\/search\?q=/);
    await page.getByRole("button", { name: `Thư qua lại với ${contact!.displayName}` }).first().click();
    await search;
    expect(decodeURIComponent(page.url())).toContain(`from:${address}`);
    await expect(page.locator(".bm-conv-main").first()).toBeVisible();
    await expectNoHorizontalScroll(page);
  } finally {
    if (!existed) await call(page, "POST", "/api/v1/contacts/delete", { ids: [contact!.id] });
  }
});
