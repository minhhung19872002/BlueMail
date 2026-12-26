import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, signIn, tag } from "./helpers";

test("a weekly task: completing it brings the next one a week later", async ({ page }) => {
  const title = `Báo cáo tuần ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/tasks");
  const box = page.getByRole("textbox", { name: "Thêm việc" });
  await box.fill(title);
  await box.press("Enter");
  await page.getByText(title).click();

  const drawer = page.getByRole("dialog", { name: "Việc" });
  // A repeat needs a due date: the form says so first.
  await drawer.getByRole("combobox", { name: "Lặp lại" }).click();
  await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Hằng tuần" }).click();
  await drawer.getByRole("button", { name: "Lưu" }).click();
  await expect(drawer.getByText("Hãy chọn ngày hạn cho việc lặp lại.")).toBeVisible();
  await drawer.getByRole("textbox", { name: "Hạn" }).fill("2026-12-04");
  await drawer.getByRole("textbox", { name: "Hạn" }).press("Enter");
  const saved = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PATCH");
  await drawer.getByRole("button", { name: "Lưu" }).click();
  expect((await saved).ok()).toBeTruthy();
  await expect(page.locator("li", { hasText: title }).getByText("Hằng tuần")).toBeVisible();
  await expectNoHorizontalScroll(page);

  const done = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PATCH");
  await page.getByRole("checkbox", { name: `Hoàn thành: ${title}` }).click();
  expect((await done).ok()).toBeTruthy();
  // The next occurrence is open, due a week later.
  const next = page.locator("li", { hasText: title });
  await expect(next).toHaveCount(1);
  await expect(next.getByText("Hằng tuần")).toBeVisible();
  await expect(next.getByText(/11 thg 12/)).toBeVisible();

  // Leave the list as it was: delete the next occurrence.
  await page.getByText(title).click();
  await drawer.getByRole("button", { name: "Xoá việc" }).click();
  const removed = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "DELETE");
  await page.getByRole("dialog").getByRole("button", { name: /OK|Đồng ý/ }).last().click();
  expect((await removed).ok()).toBeTruthy();
  await expect(page.locator("li", { hasText: title })).toHaveCount(0);
});

test("the custom repeat dialog says what the number after \"End after\" counts (BUG-767)", async ({ page }) => {
  const title = `Lặp lại tuỳ chỉnh ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/tasks");
  const box = page.getByRole("textbox", { name: "Thêm việc" });
  await box.fill(title);
  await box.press("Enter");
  await page.getByText(title).click();
  const drawer = page.getByRole("dialog", { name: "Việc" });
  await drawer.getByRole("combobox", { name: "Lặp lại" }).click();
  await page.locator(".ant-select-dropdown:visible .ant-select-item-option").last().click();
  const dialog = page.getByRole("dialog", { name: "Lặp lại" });
  await expect(dialog.getByText("lần", { exact: true })).toBeVisible();
  await dialog.getByRole("button", { name: "Hủy" }).click();

  await drawer.getByRole("button", { name: "Xoá việc" }).click();
  const removed = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "DELETE");
  await page.getByRole("dialog").getByRole("button", { name: /OK|Đồng ý/ }).last().click();
  expect((await removed).ok()).toBeTruthy();
});

test("steps inside a task, as Microsoft To Do", async ({ page }) => {
  const title = `Chuẩn bị họp ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/tasks");
  const box = page.getByRole("textbox", { name: "Thêm việc" });
  await box.fill(title);
  await box.press("Enter");
  await page.getByText(title).click();
  const drawer = page.getByRole("dialog", { name: "Việc" });
  const add = drawer.getByRole("textbox", { name: "Thêm bước" });
  for (const step of ["Đặt phòng", "Gửi tài liệu"]) {
    const saved = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PATCH");
    await add.fill(step);
    await add.press("Enter");
    expect((await saved).ok()).toBeTruthy();
  }
  const ticked = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PATCH");
  await drawer.getByRole("checkbox", { name: "Xong: Đặt phòng" }).check();
  expect((await ticked).ok()).toBeTruthy();
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: `out/task-steps-${page.viewportSize()?.width}.png` });
  await drawer.getByRole("button", { name: "Đóng" }).click();
  await expect(page.locator("li", { hasText: title }).getByText("1/2")).toBeVisible();

  // Clean up.
  await page.getByText(title).click();
  await drawer.getByRole("button", { name: "Xoá việc" }).click();
  await page.getByRole("dialog").getByRole("button", { name: /OK|Đồng ý/ }).last().click();
  await expect(page.locator("li", { hasText: title })).toHaveCount(0);
});

test("a custom repeat: every 2 weeks on Monday and Friday, ending on a date", async ({ page }) => {
  const title = `Trực ca ${tag()}`;
  await signIn(page, "emma.smith@bluemail.test", "/tasks");
  const box = page.getByRole("textbox", { name: "Thêm việc" });
  await box.fill(title);
  await box.press("Enter");
  await page.getByText(title).click();

  const drawer = page.getByRole("dialog", { name: "Việc" });
  await drawer.getByRole("textbox", { name: "Hạn" }).fill("2026-12-04");
  await drawer.getByRole("textbox", { name: "Hạn" }).press("Enter");
  await drawer.getByRole("combobox", { name: "Lặp lại" }).click();
  await page.locator(".ant-select-dropdown:visible .ant-select-item-option", { hasText: "Tùy chỉnh…" }).click();

  const editor = page.getByRole("dialog", { name: "Lặp lại" });
  await editor.getByRole("spinbutton", { name: "Lặp lại mỗi" }).fill("2");
  await editor.getByRole("checkbox", { name: "Thứ 2" }).check();
  await editor.getByRole("checkbox", { name: "Thứ 6" }).check();
  await editor.getByRole("radio", { name: "Kết thúc vào" }).check();
  await editor.getByRole("textbox", { name: "Kết thúc vào" }).fill("2026-12-18");
  await editor.getByRole("textbox", { name: "Kết thúc vào" }).press("Enter");
  await page.screenshot({ path: `out/task-repeat-custom-${page.viewportSize()?.width}.png` });
  // While choosing, the field still shows the old value (not "Custom…").
  await expect(drawer.getByText("Tùy chỉnh…")).toHaveCount(0);
  await editor.getByRole("button", { name: "Lưu" }).click();
  await expect(editor).toHaveCount(0);
  await expect(drawer.getByText(/^Mỗi 2 tuần vào/)).toBeVisible();
  await page.screenshot({ path: `out/task-repeat-chosen-${page.viewportSize()?.width}.png` });

  const saved = page.waitForResponse((r) => r.url().includes("/api/v1/tasks/") && r.request().method() === "PATCH");
  await drawer.getByRole("button", { name: "Lưu" }).click();
  const body = await (await saved).json();
  expect(body.data.recurrence).toBe("WEEKLY;INTERVAL=2;BYDAY=MO,FR;UNTIL=2026-12-18");
  await expect(page.locator("li", { hasText: title }).getByText(/^Mỗi 2 tuần vào .+ đến 18 thg 12, 2026$/)).toBeVisible();
  await expectNoHorizontalScroll(page);

  // Taken away again, with what failed runs left: the list of this person had grown long.
  await page.evaluate(async () => {
    const headers = { "X-BlueMail-Csrf": "1" };
    const all = (await (await fetch("/api/v1/tasks?view=my", { headers })).json()).data as { id: string; title: string }[];
    for (const x of all.filter((x) => /^Trực ca [a-z0-9]{1,6}$/.test(x.title))) await fetch(`/api/v1/tasks/${x.id}`, { method: "DELETE", headers });
  });
  await page.reload();
  await expect(page.getByRole("textbox", { name: "Thêm việc" })).toBeVisible();
  await expect(page.locator("li", { hasText: /^Trực ca / })).toHaveCount(0);
});
