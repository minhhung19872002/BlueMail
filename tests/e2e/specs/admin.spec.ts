import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, signIn, tag } from "./helpers";

test.describe("administration", () => {
  test("add a domain, share it with another mail system, remove it; people come from BlueID", async ({ page }) => {
    const t = tag();
    await signIn(page, "admin@bluemail.test", "/admin/domains");
    // Leftovers of failed runs.
    const left = await page.evaluate(async () => {
      const list: { id: string; domain: string }[] = (await (await fetch("/api/v1/admin/domains")).json()).data;
      const old = list.filter((d) => /^e2e-[a-z0-9]+\.test$/.test(d.domain));
      for (const d of old) await fetch(`/api/v1/admin/domains/${d.id}`, { method: "DELETE", headers: { "X-BlueMail-Csrf": "1" } });
      return old.length;
    });
    if (left) await page.reload();

    // A new domain appears unverified, with the DNS records to publish.
    const domain = `e2e-${t}.test`;
    await page.getByRole("textbox", { name: "Tên miền mới, ví dụ congty.vn" }).fill(domain);
    await page.getByRole("button", { name: /^(plus )?Thêm$/ }).click();
    // Its record table (MX, SPF, DKIM, DMARC… to publish) opens with it.
    await expect(page.getByRole("row").filter({ hasText: domain }).first()).toBeVisible();
    const drawer = page.locator(".ant-drawer-open");
    await expect(drawer.getByRole("cell", { name: "MX", exact: true }).first()).toBeVisible();

    // Mail routing (docs/00 D39): every mailbox here by default; shared with another mail system on request.
    await expect(drawer.getByRole("radio", { name: /Mọi hộp thư đều ở BlueMail/ })).toBeChecked();
    const saved = page.waitForResponse((r) => r.url().includes("/mail-routing") && r.request().method() === "PUT");
    await drawer.getByRole("radio", { name: /Dùng chung với hệ thống thư khác/ }).click(); // follows the saved setting
    expect((await saved).ok()).toBe(true);
    await expect(drawer.getByRole("radio", { name: /Dùng chung với hệ thống thư khác/ })).toBeChecked();
    await expect(drawer.getByRole("textbox", { name: "Địa chỉ nhận thư lạc" })).toHaveCount(0); // no catch-all on a shared domain
    await expectNoHorizontalScroll(page);

    // Remove it again (it has no users), so the spec can run again.
    await drawer.getByRole("button", { name: /Xoá$/ }).click();
    const removed = page.waitForResponse((r) => r.url().includes("/api/v1/admin/domains/") && r.request().method() === "DELETE");
    await page.locator(".ant-modal-confirm .ant-btn-dangerous").click();
    expect((await removed).ok()).toBe(true);
    await expect(page.getByRole("row").filter({ hasText: domain })).toHaveCount(0);

    // People, addresses and passwords are BlueID's (docs/13): the list shows them, with the way to the BlueID portal.
    await page.goto("/admin/users");
    await expect(page.getByText("Người dùng, địa chỉ và mật khẩu được quản lý ở cổng BlueID", { exact: false })).toBeVisible();
    await expect(page.getByRole("link", { name: "Mở cổng BlueID" })).toBeVisible();
    await page.getByPlaceholder("Tìm theo tên hoặc địa chỉ").fill("aarav");
    await expect(page.getByText("aarav.kim@bluemail.test")).toBeVisible();
    await expectNoHorizontalScroll(page);
  });
});
