import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, signIn, tag } from "./helpers";

// Cloud migration admin tab (docs/00 D45). No real Entra/Google app exists: the spec never checks or runs against a source,
// it only adds a connection with made-up IDs, looks at the batch form and deletes the connection again.
test("cloud migration: connection added and removed, batch form reads the people list", async ({ page }) => {
  await signIn(page, "admin@bluemail.test", "/admin/migration");
  // Leftovers of a failed earlier run go first.
  await page.evaluate(async () => {
    const list = (await (await fetch("/api/v1/admin/migration/connections")).json()).data as { id: string; name: string }[];
    for (const c of list.filter((x) => x.name.startsWith("E2E migration "))) {
      await fetch(`/api/v1/admin/migration/connections/${c.id}`, { method: "DELETE", headers: { "X-BlueMail-Csrf": "1" } });
    }
  });
  await page.reload();
  await expect(page.getByText("Từ Microsoft 365 / Google").first()).toBeVisible();

  const name = `E2E migration ${tag()}`;
  await page.getByRole("button", { name: "Thêm kết nối" }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Tên").fill(name);
  await dialog.getByLabel("Directory (tenant) ID").fill("not-a-guid");
  await dialog.getByLabel("Application (client) ID").fill("66666666-7777-8888-9999-000000000000");
  await dialog.getByLabel("Client secret").fill("made-up-secret");
  const refused = page.waitForResponse((r) => r.url().endsWith("/admin/migration/connections") && r.request().method() === "POST");
  await dialog.getByRole("button", { name: "Lưu" }).click();
  expect((await refused).status(), "a directory ID that is not a GUID").toBe(400);

  await dialog.getByLabel("Directory (tenant) ID").fill("11111111-2222-3333-4444-555555555555");
  const saved = page.waitForResponse((r) => r.url().endsWith("/admin/migration/connections") && r.request().method() === "POST");
  await dialog.getByRole("button", { name: "Lưu" }).click();
  const body = await (await saved).text();
  expect(body).not.toContain("made-up-secret");
  const row = page.getByRole("row").filter({ hasText: name });
  await expect(row.getByText("Đã lưu (mã hoá)")).toBeVisible();
  await expectNoHorizontalScroll(page);

  await page.getByRole("button", { name: "Đợt chuyển mới" }).click();
  const batch = page.getByRole("dialog");
  await batch.getByLabel(/Người \(địa chỉ ở nguồn/).fill("source,target\nanna@contoso.com,anna@bluemail.test\nbroken line\nbinh@contoso.com;binh@bluemail.test");
  await expect(batch.getByText("Đã nhận 2 người.", { exact: false })).toBeVisible();
  await expect(batch.getByRole("button", { name: "Tạo và chạy" })).toBeDisabled(); // no connection or name chosen yet
  await expectNoHorizontalScroll(page);
  await batch.getByRole("button", { name: /^(Huỷ|Hủy)$/ }).click();

  await row.getByRole("button", { name: "Xoá" }).click();
  const gone = page.waitForResponse((r) => r.url().includes("/admin/migration/connections/") && r.request().method() === "DELETE");
  await page.locator(".ant-popover").getByRole("button", { name: /^(OK|Có|Đồng ý)$/ }).click();
  expect((await gone).status()).toBe(200);
  await expect(page.getByRole("row").filter({ hasText: name })).toHaveCount(0);
});
