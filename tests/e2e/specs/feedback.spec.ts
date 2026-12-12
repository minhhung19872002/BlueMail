import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, signIn, tag } from "./helpers";

// P-MAIL-17 (docs/00 D47): Help › Send feedback goes to the organisation's administrators; the policy user_feedback turns it off.
const csrf = { "X-BlueMail-Csrf": "1" };

test("Send feedback from the account menu; the administrator's policy hides it", async ({ page, browser }) => {
  await signIn(page, "minh.jensen@bluemail.test");
  await page.getByRole("button", { name: /Tài khoản/ }).click();
  await page.getByRole("menuitem", { name: "Gửi góp ý" }).click();
  const dialog = page.getByRole("dialog", { name: "Gửi góp ý" });
  await expect(dialog).toBeVisible();
  // The form starts on the page's area (mail) and on "Report a problem"; the text is required.
  await expect(dialog.getByRole("combobox", { name: "Về phần" })).toBeVisible();
  await dialog.getByRole("button", { name: "Gửi", exact: true }).click();
  await expect(dialog.getByText("Hãy viết vài chữ.")).toBeVisible();
  // antd button radios hide their input: click the label.
  await dialog.locator("label").filter({ hasText: "Đề xuất" }).click();
  await expect(dialog.getByRole("radio", { name: "Đề xuất" })).toBeChecked();
  await dialog.getByRole("list", { name: /mấy sao/ }).getByRole("listitem").nth(3).click();
  await dialog.getByRole("textbox", { name: "Nội dung góp ý" }).fill(`Thêm chế độ đọc to ${tag()}`);
  await dialog.getByRole("checkbox", { name: "Quản trị viên được liên hệ với tôi về góp ý này" }).check();
  await expectNoHorizontalScroll(page);
  const sent = page.waitForResponse((r) => r.url().endsWith("/api/v1/me/feedback") && r.request().method() === "POST");
  await dialog.getByRole("button", { name: "Gửi", exact: true }).click();
  const response = await sent;
  expect(response.ok()).toBeTruthy();
  const body = response.request().postDataJSON() as { kind: string; rating: number | null; area: string; platform: string; contactAllowed: boolean };
  expect(body).toMatchObject({ kind: "SUGGESTION", rating: 4, area: "mail", platform: "web", contactAllowed: true });
  await expect(dialog).toBeHidden();
  await expect(page.getByText("Cảm ơn bạn. Góp ý đã được gửi tới quản trị viên.")).toBeVisible();

  // Desktop: the same command on the ribbon's Help tab.
  if (!isPhone(page)) {
    await page.getByRole("tab", { name: "Trợ giúp" }).click();
    await page.getByRole("button", { name: "Gửi góp ý" }).click();
    await expect(dialog).toBeVisible();
    await dialog.getByRole("button", { name: /Huỷ|Hủy|Cancel/ }).click();
  }

  // The organisation turns feedback off: the item is gone and the server refuses.
  const admin = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  try {
    await signIn(admin, "admin@bluemail.test", "/admin/policies");
    expect((await admin.request.put("/api/v1/admin/policies/user_feedback", { headers: csrf, data: { value: false } })).status()).toBe(200);
    await page.reload();
    await page.getByRole("button", { name: /Tài khoản/ }).click();
    await expect(page.getByRole("menuitem", { name: "Đăng xuất" })).toBeVisible();
    await expect(page.getByRole("menuitem", { name: "Gửi góp ý" })).toHaveCount(0);
    const refused = await page.request.post("/api/v1/me/feedback", {
      headers: csrf, data: { kind: "PROBLEM", text: "x", area: "mail", platform: "web", contactAllowed: false },
    });
    expect(refused.status()).toBe(403);
    expect(await refused.text()).toContain("feedback_disabled");
  } finally {
    await admin.request.put("/api/v1/admin/policies/user_feedback", { headers: csrf, data: { value: null } });
    await admin.close();
  }
});
