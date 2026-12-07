import { crc32 } from "node:zlib";
import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, openCompose, signIn, tag } from "./helpers";

// View an Office attachment in BlueOffice (docs/16, D46): BlueMail is the read-only WOPI host. Needs the BlueOffice dev running
// (web shell on BM_OFFICE_URL, its API behind it, BlueMail registered as a host there) and the API started with BM_OFFICE_URL.
const office = process.env.BM_E2E_OFFICE_URL;

/** A minimal Word document: a zip (stored, no compression) of the three parts Word needs. */
function docx(text: string): Buffer {
  const files: [string, string][] = [
    ["[Content_Types].xml", `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>`],
    ["_rels/.rels", `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>`],
    ["word/document.xml", `<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>${text}</w:t></w:r></w:p></w:body></w:document>`],
  ];
  const locals: Buffer[] = [];
  const centrals: Buffer[] = [];
  let offset = 0;
  for (const [name, content] of files) {
    const n = Buffer.from(name, "utf8");
    const data = Buffer.from(content, "utf8");
    const crc = crc32(data);
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0); local.writeUInt16LE(20, 4); local.writeUInt16LE(0x0800, 6); local.writeUInt16LE(0, 8);
    local.writeUInt32LE(crc, 14); local.writeUInt32LE(data.length, 18); local.writeUInt32LE(data.length, 22); local.writeUInt16LE(n.length, 26);
    const central = Buffer.alloc(46);
    central.writeUInt32LE(0x02014b50, 0); central.writeUInt16LE(20, 4); central.writeUInt16LE(20, 6); central.writeUInt16LE(0x0800, 8);
    central.writeUInt32LE(crc, 16); central.writeUInt32LE(data.length, 20); central.writeUInt32LE(data.length, 24); central.writeUInt16LE(n.length, 28);
    central.writeUInt32LE(offset, 42);
    locals.push(local, n, data);
    centrals.push(central, n);
    offset += local.length + n.length + data.length;
  }
  const dir = Buffer.concat(centrals);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0); end.writeUInt16LE(files.length, 8); end.writeUInt16LE(files.length, 10);
  end.writeUInt32LE(dir.length, 12); end.writeUInt32LE(offset, 16);
  return Buffer.concat([...locals, dir, end]);
}

test("a Word attachment opens read-only in BlueOffice from the reading pane", async ({ page }) => {
  test.skip(!office, "set BM_E2E_OFFICE_URL (BlueOffice dev) and start the API with BM_OFFICE_URL");
  const t = tag();
  const subject = `Hợp đồng ${t}`;
  const phrase = `Noi dung hop dong ${t}`;
  await signIn(page, "minh.jensen@bluemail.test");
  const me = await page.evaluate(async () => (await (await fetch("/api/v1/me")).json()).data.email as string);
  await openCompose(page);
  const to = page.getByRole("combobox", { name: "Tới" });
  await to.fill(me);
  await to.press("Enter");
  await page.getByPlaceholder("Tiêu đề").fill(subject);
  await page.locator(".ProseMirror").first().fill("Gửi kèm hợp đồng.");
  const chooser = page.waitForEvent("filechooser");
  await page.getByRole("button", { name: "Đính kèm tệp" }).click();
  await (await chooser).setFiles({ name: `hop-dong-${t}.docx`, mimeType: "application/vnd.openxmlformats-officedocument.wordprocessingml.document", buffer: docx(phrase) });
  await expect(page.locator(".ant-modal, .bm-compose").getByRole("progressbar")).toHaveCount(0);
  const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
  await page.getByRole("button", { name: "Gửi", exact: true }).click();
  expect((await sent).status()).toBe(200);
  const row = page.locator(".bm-conv", { hasText: subject });
  await expect(async () => {
    await page.goto("/mail/inbox");
    await expect(row).toHaveCount(1, { timeout: 3_000 });
  }).toPass({ timeout: 90_000, intervals: [3_000] });
  await row.locator(".bm-conv-main").click();

  const started = page.waitForResponse((r) => r.url().includes("/office-view") && r.request().method() === "POST");
  await page.locator(".bm-attachments").getByRole("button", { name: "Xem" }).first().click();
  expect((await started).status()).toBe(200);
  const frame = page.frameLocator("iframe.bm-preview-office");
  // BlueOffice's server fetched the file from the WOPI host (token + proof) and shows its text.
  await expect(frame.getByText(phrase)).toBeVisible({ timeout: 60_000 });
  await expectNoHorizontalScroll(page);
});
