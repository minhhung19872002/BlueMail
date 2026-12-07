import { expect, test, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, openCompose, signIn, tag } from "./helpers";

// BlueDrive with the real Drive dev (docs/16 D1-D3): save an attachment to Drive, attach a Drive file as a link (granted on send) and as
// a copy. Needs Drive's API and web running, BlueID's exchange rule api.mail -> api.drive (drive.write), and the API started with
// BM_DRIVE_API_URL, BM_DRIVE_RESOURCE and BM_DRIVE_WEB_URL.
const driveWeb = process.env.BM_E2E_DRIVE_WEB_URL;
// People with a mail and a Drive licence at BlueID dev (minh.jensen has no Drive licence).
const driveUser = process.env.BM_E2E_DRIVE_USER ?? "elif.sharma@bluemail.test";
const recipient = process.env.BM_E2E_DRIVE_RECIPIENT ?? "aarav.kim@bluemail.test";

async function sendToSelf(page: Page, subject: string, fileName: string): Promise<string> {
  const me = await page.evaluate(async () => (await (await fetch("/api/v1/me")).json()).data.email as string);
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill(me);
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Tệp đính kèm cho BlueDrive.");
  const chooser = page.waitForEvent("filechooser");
  await page.getByRole("button", { name: "Đính kèm tệp" }).click();
  await (await chooser).setFiles({ name: fileName, mimeType: "text/plain", buffer: Buffer.from(`noi dung ${subject}`) });
  await expect(page.locator(".ant-modal, .bm-compose").getByRole("progressbar")).toHaveCount(0);
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);
  return me;
}

/** Opens Drive's picker from the compose window and chooses the file named marker. */
async function pickFromDrive(page: Page, marker: string): Promise<void> {
  const popupOpened = page.waitForEvent("popup");
  await page.getByRole("button", { name: "Đính kèm từ BlueDrive" }).click();
  const popup = await popupOpened;
  await popup.getByRole("tab", { name: /gần đây|recent/i }).click({ timeout: 60_000 });
  await popup.getByRole("checkbox", { name: new RegExp(marker) }).check();
  const closed = popup.waitForEvent("close");
  await popup.getByRole("button", { name: /^(chọn|select)$/i }).click();
  await closed;
  await expect(page.getByText("Bạn muốn đính kèm thế nào?")).toBeVisible();
}

test("attachments go to BlueDrive and Drive files come back as a link or a copy", async ({ page }) => {
  test.skip(!driveWeb, "set BM_E2E_DRIVE_WEB_URL (BlueDrive dev web) and start the API with the BM_DRIVE_* settings");
  test.setTimeout(240_000);
  const t = tag();
  const subject = `Lưu Drive ${t}`;
  const fileName = `drive-${t}.txt`;
  await signIn(page, driveUser);
  // Signed in to Drive web first: a picker that has to sign in passes through BlueID, whose Cross-Origin-Opener-Policy cuts the popup
  // off from BlueMail (raised with Drive and BlueID).
  const drivePage = await page.context().newPage();
  await drivePage.goto(driveWeb!);
  await drivePage.waitForURL((u) => u.origin === new URL(driveWeb!).origin && !u.pathname.startsWith("/signin"), { timeout: 60_000 });
  await drivePage.waitForLoadState("networkidle");
  await drivePage.close();
  await sendToSelf(page, subject, fileName);

  // D1: save the attachment to "Email attachments" in the user's Drive.
  const row = page.locator(".bm-conv", { hasText: subject });
  await expect(async () => {
    await page.goto("/mail/inbox");
    await expect(row).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
  await row.locator(".bm-conv-main").click();
  const saved = page.waitForResponse((r) => r.url().includes("/save-to-drive") && r.request().method() === "POST");
  await page.locator(".bm-attachments").getByRole("button", { name: "Lưu vào BlueDrive" }).first().click();
  const savedResponse = await saved;
  expect(savedResponse.status(), await savedResponse.text()).toBe(200);
  const savedBody = (await savedResponse.json()).data as { folderUrl: string; files: { name: string }[] };
  expect(savedBody.files).toHaveLength(1);
  expect(savedBody.folderUrl.startsWith(driveWeb!)).toBe(true);
  await expectNoHorizontalScroll(page);

  // D2 + D3: a new message gets the saved file as a view link and as a copy; sending grants the recipient.
  await page.goto("/mail/inbox");
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill(recipient);
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(`Liên kết Drive ${t}`);
  await page.locator(".ProseMirror").first().fill("Mời xem tệp.");

  await pickFromDrive(page, `drive-${t}`);
  await page.getByText("Chia sẻ liên kết: người nhận được xem").click();
  await page.getByRole("button", { name: "Đính kèm", exact: true }).click();
  await expect(page.locator(".ProseMirror a", { hasText: `drive-${t}` })).toHaveCount(1);

  await pickFromDrive(page, `drive-${t}`);
  await page.getByText("Đính kèm bản sao").click();
  const copied = page.waitForResponse((r) => r.url().includes("/uploads/from-drive") && r.request().method() === "POST");
  await page.getByRole("button", { name: "Đính kèm", exact: true }).click();
  const copiedResponse = await copied;
  expect(copiedResponse.status(), await copiedResponse.text()).toBe(200);
  await expect(page.locator(".bm-compose, .ant-modal").getByText(`drive-${t}`).first()).toBeVisible();
  await page.screenshot({ path: `out/drive-compose-${test.info().project.name}.png` });

  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  const sentResponse = await sent;
  expect(sentResponse.status(), await sentResponse.text()).toBe(200);
  const shares = ((await sentResponse.json()).data.driveShares ?? []) as { email: string; outcome: string; reason?: string }[];
  console.log("drive shares", JSON.stringify(shares.map((s) => ({ outcome: s.outcome, reason: s.reason }))));
  expect(shares).toHaveLength(1);
  expect(["granted", "link_only"]).toContain(shares[0].outcome);
});
