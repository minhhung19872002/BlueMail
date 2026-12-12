import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { expect, test, type Page } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, openCompose, signIn, tag } from "./helpers";

// S/MIME (docs/00 D44): emma imports a digital ID in Settings › Email security, signs and encrypts a message to minh, and minh
// reads it with the signature and encryption bars. The test CA is made here with OpenSSL (BM_OPENSSL, default "openssl") and
// trusted through the organisation policy smime_trusted_roots for the run; everything is put back in `finally`.

const openssl = process.env.BM_OPENSSL ?? "openssl";
const PfxPassword = "e2e-pfx-pass";
const csrf = { "X-BlueMail-Csrf": "1" };

interface Pki { dir: string; caPem: string; pfx: (who: string) => string }

function makePki(people: Record<string, string>): Pki {
  const dir = mkdtempSync(join(tmpdir(), "bm-smime-"));
  const run = (...args: string[]) => execFileSync(openssl, args, { cwd: dir, stdio: "pipe" });
  writeFileSync(join(dir, "ca.cnf"), "[v]\nbasicConstraints=critical,CA:TRUE\nkeyUsage=critical,keyCertSign,cRLSign\nsubjectKeyIdentifier=hash\n");
  run("req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", "ca.key", "-out", "ca.pem", "-days", "30", "-subj", "/CN=BlueMail E2E S-MIME CA",
    "-config", join(dir, "ca.cnf"), "-extensions", "v", "-set_serial", "1");
  let serial = 2;
  for (const [name, email] of Object.entries(people)) {
    writeFileSync(join(dir, `${name}.cnf`),
      `[v]\nbasicConstraints=CA:FALSE\nkeyUsage=critical,digitalSignature,keyEncipherment\nextendedKeyUsage=emailProtection\nsubjectAltName=email:${email}\n`);
    run("req", "-newkey", "rsa:2048", "-nodes", "-keyout", `${name}.key`, "-out", `${name}.csr`, "-subj", `/CN=${name}/emailAddress=${email}`);
    run("x509", "-req", "-in", `${name}.csr`, "-CA", "ca.pem", "-CAkey", "ca.key", "-set_serial", String(serial++), "-days", "30",
      "-out", `${name}.pem`, "-extfile", join(dir, `${name}.cnf`), "-extensions", "v");
    run("pkcs12", "-export", "-inkey", `${name}.key`, "-in", `${name}.pem`, "-certfile", "ca.pem", "-out", `${name}.pfx`, "-passout", `pass:${PfxPassword}`);
  }
  return { dir, caPem: readFileSync(join(dir, "ca.pem"), "utf8"), pfx: (who) => join(dir, `${who}.pfx`) };
}

interface SmimeState { identities: { id: string; subject: string }[]; certificates: { id: string; address: string }[] }

async function smimeState(page: Page): Promise<SmimeState> {
  const r = await page.request.get("/api/v1/smime");
  expect(r.ok()).toBeTruthy();
  return (await r.json()).data as SmimeState;
}

/** Removes the person's digital IDs from this test CA and every collected certificate of the given addresses. */
async function cleanUp(page: Page, addresses: string[]) {
  const s = await smimeState(page);
  for (const id of s.identities.filter((x) => /CN=(Emma Smith|Minh Jensen) E2E/.test(x.subject))) await page.request.delete(`/api/v1/smime/identities/${id.id}`, { headers: csrf });
  for (const c of s.certificates.filter((x) => addresses.includes(x.address))) await page.request.delete(`/api/v1/smime/certificates/${c.id}`, { headers: csrf });
}

async function openConversation(page: Page, subject: string) {
  await expect(async () => {
    await page.goto(`/mail/search?q=${encodeURIComponent(`subject:"${subject}"`)}`);
    await expect(page.locator(".bm-conv-main", { hasText: subject }).first()).toBeVisible({ timeout: 3_000 });
  }).toPass({ timeout: 60_000, intervals: [2_000] });
  await page.locator(".bm-conv-main", { hasText: subject }).first().click();
}

test("S/MIME: import a digital ID, sign and encrypt, read with the signature and encryption bars", async ({ page, browser }) => {
  test.skip(isPhone(page) && !process.env.BM_E2E_SMIME_PHONE, "the mail flow runs once (desktop); the phone run checks the settings page");
  const emmaAddress = "emma.smith@bluemail.test";
  const minhAddress = "minh.jensen@bluemail.test";
  const pki = makePki({ "Emma Smith E2E": emmaAddress, "Minh Jensen E2E": minhAddress });
  const admin = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  const minh = await browser.newPage({ viewport: page.viewportSize() ?? undefined });
  let oldRoots: unknown = null;
  try {
    // The organisation trusts the test CA for this run.
    await signIn(admin, "admin@bluemail.test", "/admin/policies");
    const policies = (await (await admin.request.get("/api/v1/admin/policies")).json()).data as { key: string; tenantValue: unknown }[];
    oldRoots = policies.find((p) => p.key === "smime_trusted_roots")?.tenantValue ?? null;
    const set = await admin.request.put("/api/v1/admin/policies/smime_trusted_roots", { headers: csrf, data: { value: pki.caPem } });
    expect(set.status()).toBe(200);

    // minh has a digital ID too (imported through the API), so mail can be encrypted to him.
    await signIn(minh, minhAddress);
    await cleanUp(minh, [emmaAddress]);
    const imported = await minh.request.post("/api/v1/smime/identities", {
      headers: csrf,
      multipart: { file: { name: "minh.pfx", mimeType: "application/x-pkcs12", buffer: readFileSync(pki.pfx("Minh Jensen E2E")) }, password: PfxPassword },
    });
    expect(imported.status()).toBe(200);

    // emma imports hers in Settings › Email security.
    await signIn(page, emmaAddress, "/settings?tab=security");
    await cleanUp(page, [minhAddress]);
    await page.reload();
    const security = page.getByTestId("email-security");
    await expect(security.getByText("Chưa có chứng thư số.")).toBeVisible();
    await security.locator("input[type=file]").setInputFiles(pki.pfx("Emma Smith E2E"));
    await security.getByRole("textbox", { name: "Mật khẩu của tệp" }).fill("wrong password");
    let answer = page.waitForResponse((r) => new URL(r.url()).pathname === "/api/v1/smime/identities" && r.request().method() === "POST");
    await security.getByRole("button", { name: "Nhập", exact: true }).click();
    expect((await answer).status()).toBe(400);
    await security.getByRole("textbox", { name: "Mật khẩu của tệp" }).fill(PfxPassword);
    answer = page.waitForResponse((r) => new URL(r.url()).pathname === "/api/v1/smime/identities" && r.request().method() === "POST");
    await security.getByRole("button", { name: "Nhập", exact: true }).click();
    expect((await answer).status()).toBe(200);
    // In the table of digital IDs (the chosen file's name leaves the upload list with an animation).
    await expect(security.getByRole("table").getByText("Emma Smith E2E")).toBeVisible();
    await expect(security.getByRole("table").getByText("Mặc định")).toBeVisible();
    await expect(security.locator(".ant-upload-list-item")).toHaveCount(0);
    await expectNoHorizontalScroll(page);
    await page.screenshot({ path: "out/smime-settings.png" });

    // Sign and encrypt one message to minh; an outside address without a certificate is flagged before sending.
    const subject = `Hợp đồng ký số ${tag()}`;
    await page.goto("/mail/inbox");
    await openCompose(page);
    const to = page.getByRole("combobox", { name: "Tới" });
    await to.fill("lan@doitac.test");
    await to.press("Enter");
    await page.getByPlaceholder("Tiêu đề").fill(subject);
    await page.locator(".ProseMirror").first().fill("Gửi anh Minh bản hợp đồng đã ký số.");
    await page.getByTestId("smime-sign").click();
    await page.getByTestId("smime-encrypt").click();
    await expect(page.getByTestId("smime-encrypt")).toHaveAttribute("aria-pressed", "true");
    await expect(page.getByText("Chưa có chứng thư của: lan@doitac.test", { exact: false })).toBeVisible();
    await to.press("Backspace"); // removes the last recipient chip (lan@)
    await to.fill(minhAddress);
    await to.press("Enter");
    await expect(page.getByText("Chưa có chứng thư của:", { exact: false })).toHaveCount(0);
    await expect(page.getByText("Đã lưu")).toBeVisible();
    await page.screenshot({ path: "out/smime-compose.png" });
    const sent = page.waitForResponse((r) => /\/drafts\/[^/]+\/send$/.test(new URL(r.url()).pathname) && r.request().method() === "POST");
    await page.getByRole("button", { name: "Gửi", exact: true }).click();
    expect((await sent).status()).toBe(200);

    // minh reads it: encrypted, and signed by Emma with a valid signature.
    await openConversation(minh, subject);
    const banner = minh.getByTestId("smime-banner");
    await expect(banner.getByText("Thư được mã hoá bằng S/MIME.")).toBeVisible();
    await expect(banner.getByText("Thư được Emma Smith E2E ký số. Chữ ký hợp lệ.")).toBeVisible();
    await expect(minh.locator(".bm-thread iframe").last().contentFrame().getByText("Gửi anh Minh bản hợp đồng đã ký số.")).toBeVisible();
    // The S/MIME layer is no attachment: no paper clip, no smime.p7m chip in the list.
    await expect(minh.getByText("smime.p7m")).toHaveCount(0);
    await expect(minh.locator(".bm-conv-main", { hasText: subject }).getByLabel("Có tệp đính kèm")).toHaveCount(0);
    await banner.getByRole("button", { name: "Chi tiết" }).click();
    await expect(minh.locator(".bm-smime-details").getByText("BlueMail E2E S-MIME CA")).toBeVisible();
    await expectNoHorizontalScroll(minh);
    await minh.screenshot({ path: "out/smime-read.png" });

    // emma's own Sent copy opens too (it is encrypted to her as well).
    await openConversation(page, subject);
    await expect(page.getByTestId("smime-banner").getByText("Thư được mã hoá bằng S/MIME.")).toBeVisible();
    await expect(page.locator(".bm-thread iframe").last().contentFrame().getByText("Gửi anh Minh bản hợp đồng đã ký số.")).toBeVisible();

    // Removing the digital ID in the settings page.
    await page.goto("/settings?tab=security");
    await page.getByTestId("email-security").getByRole("button", { name: "Gỡ" }).first().click();
    const removed = page.waitForResponse((r) => /\/api\/v1\/smime\/identities\/[^/]+$/.test(new URL(r.url()).pathname) && r.request().method() === "DELETE");
    await page.getByRole("tooltip").getByRole("button", { name: /OK|Đồng ý|Có/ }).click();
    expect((await removed).status()).toBe(200);
    await expect(page.getByTestId("email-security").getByText("Chưa có chứng thư số.")).toBeVisible();
  } finally {
    await cleanUp(page, [minhAddress]).catch(() => undefined);
    await cleanUp(minh, [emmaAddress]).catch(() => undefined);
    await admin.request.put("/api/v1/admin/policies/smime_trusted_roots", { headers: csrf, data: { value: oldRoots } }).catch(() => undefined);
    await admin.close();
    await minh.close();
    rmSync(pki.dir, { recursive: true, force: true });
  }
});

test("S/MIME settings page fits a phone", async ({ page }) => {
  test.skip(!isPhone(page), "phone layout only");
  await signIn(page, "emma.smith@bluemail.test", "/settings?tab=security");
  await expect(page.getByTestId("email-security")).toBeVisible();
  await expectNoHorizontalScroll(page);
  await page.screenshot({ path: "out/smime-settings-phone.png" });
});
