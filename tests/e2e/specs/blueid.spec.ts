import { createHash, X509Certificate } from "node:crypto";
import { connect as tlsConnect, type PeerCertificate, type TLSSocket } from "node:tls";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { expect, test, type Browser, type BrowserContext, type Page } from "@playwright/test";

// docs/13 mandatory e2e against the real BlueID dev (BlueID docs/12). Needs, besides the BlueID dev:
//   BM_IDENTITY=blueid sh scripts/dev-run.sh api   and   BM_IDENTITY=blueid sh scripts/dev-run.sh imap   (database bluemail_blueid),
//   vite on 5173 with web/public/config.json "auth": "bff", and a mail.standard subscription in bluemail.test (docs/13 R7).
// Run with BM_E2E_BLUEID=1. The browser reaches id.blue.test without a hosts line (Chrome host resolver rule) and trusts exactly
// the certificates the BlueID dev Caddy serves (SPKI pins taken from the live connection); certificate checks stay on otherwise.
const enabled = process.env.BM_E2E_BLUEID === "1";
const blueIdHost = "id.blue.test";
const blueIdPort = 54443;
const portal = `https://${blueIdHost}:${blueIdPort}`;
const samplePassword = process.env.BM_E2E_BLUEID_PASSWORD ?? "Sample-User-Pass-2026"; // BlueID docs/12 section 5 (dev only)
const imapPort = Number(process.env.BM_E2E_BLUEID_IMAPS_PORT ?? 56993);
const imapCa = readFileSync(join(process.cwd(), "..", "..", "deploy", "dev", "tls", "cert.pem")); // run from tests/e2e
const tenantAdmin = "admin@bluemail.test";
const cutWithinMs = 5_000;
const webUrl = process.env.BM_WEB_URL ?? "http://localhost:5173"; // BlueMail's web as registered at BlueID (redirect URI)

/** base64 SHA-256 of the SubjectPublicKeyInfo of every certificate the server sends (Chrome's --ignore-certificate-errors-spki-list). */
async function servedSpkiPins(): Promise<string> {
  const chain = await new Promise<PeerCertificate>((resolve, reject) => {
    const s = tlsConnect({ host: "127.0.0.1", port: blueIdPort, servername: blueIdHost, rejectUnauthorized: false }, () => {
      resolve(s.getPeerCertificate(true));
      s.end();
    });
    s.on("error", reject);
  });
  const pins: string[] = [];
  const seen = new Set<string>();
  for (let c: PeerCertificate | undefined = chain; c && !seen.has(c.fingerprint256); c = c.issuerCertificate) {
    seen.add(c.fingerprint256);
    const spki = new X509Certificate(c.raw).publicKey.export({ type: "spki", format: "der" });
    pins.push(createHash("sha256").update(spki).digest("base64"));
  }
  return pins.join(",");
}

/** Signs in at BlueID's own page (after a redirect to it). */
async function blueIdSignIn(page: Page, email: string): Promise<void> {
  await page.waitForURL((u) => u.hostname === blueIdHost, { timeout: 30_000 });
  await page.locator("#UserName").fill(email);
  await page.getByRole("button", { name: "Next" }).click();
  await page.locator("input[type=password]:visible").first().fill(samplePassword);
  await page.getByRole("button", { name: "Sign in" }).click();
}

/** A BlueMail web session of the person (BFF: the browser holds only the session cookie). */
async function mailSession(browser: Browser, email: string): Promise<{ context: BrowserContext; page: Page }> {
  const context = await browser.newContext({ locale: "en-GB" });
  const page = await context.newPage();
  await page.goto(webUrl + "/mail/inbox");
  await blueIdSignIn(page, email);
  await page.waitForURL((u) => u.port === new URL(webUrl).port && u.pathname.startsWith("/mail"), { timeout: 30_000 });
  return { context, page };
}

/** The BlueID portal as this person, at the given path. */
async function portalPage(browser: Browser, email: string, path: string): Promise<Page> {
  const page = await (await browser.newContext({ locale: "en-GB" })).newPage();
  await page.goto(portal + path);
  await blueIdSignIn(page, email);
  await page.waitForURL((u) => u.hostname === blueIdHost && u.pathname === path, { timeout: 30_000 });
  return page;
}

/** Confirms the portal's "are you sure" dialog when it asks; returns when it was confirmed (undefined: it did not ask). */
async function confirmIfAsked(page: Page): Promise<number | undefined> {
  // antd popconfirm ("Yes") or confirm modal; it appears after an animation, so wait a moment for it.
  const ok = page.locator(".ant-popover:visible .ant-btn-primary, .ant-modal-confirm:visible .ant-btn-primary, .ant-modal:visible .ant-btn-dangerous");
  try {
    await ok.first().waitFor({ state: "visible", timeout: 2_000 });
  } catch {
    return undefined;
  }
  await ok.first().click();
  return Date.now();
}

/** Returns when the change was confirmed in the portal (the moment cut times are measured from). */
async function setEnabled(admin: Page, name: string, enable: boolean): Promise<number> {
  await admin.goto(portal + "/portal/admin/users");
  const row = admin.locator("tr", { hasText: name }).first();
  await row.locator("input[type=checkbox]").check();
  await admin.getByRole("button", { name: enable ? "Enable" : "Disable", exact: true }).click();
  const clicked = Date.now();
  const at = (await confirmIfAsked(admin)) ?? clicked;
  await expect(admin.locator("tr", { hasText: name }).first()).toContainText(enable ? "Active" : "Disabled");
  return at;
}

async function setMailLicence(admin: Page, name: string, assign: boolean): Promise<void> {
  await admin.goto(portal + "/portal/admin/users");
  await admin.getByRole("button", { name, exact: true }).first().click();
  const drawer = admin.locator(".ant-drawer-open");
  await drawer.getByRole("tab", { name: "Licences" }).click();
  const has = (await drawer.innerText()).includes("mail.standard");
  if (assign && !has) {
    await drawer.locator(".ant-select").first().click({ force: true });
    await admin.locator(".ant-select-item-option:visible").filter({ hasText: "mail.standard" }).first().click();
    await expect(drawer).toContainText("mail.standard");
  } else if (!assign && has) {
    await drawer.getByRole("button", { name: "Remove" }).first().click();
    await confirmIfAsked(admin);
    await expect(drawer).not.toContainText("mail.standard");
  }
  await admin.keyboard.press("Escape");
}

async function createAppPassword(security: Page, name: string): Promise<string> {
  await security.getByRole("button", { name: "Create app password" }).click();
  const dialog = security.locator(".ant-modal:visible").last();
  await dialog.locator(".ant-select").first().click();
  await security.locator(".ant-select-item-option:visible").filter({ hasText: "BlueMail" }).first().click();
  await security.locator("#ap-name").fill(name);
  await dialog.getByRole("button", { name: "Create app password" }).click();
  const shown = security.locator(".ant-modal:visible").last();
  await expect(shown).toContainText("shown only once");
  const secret = /\b([a-z]{4}[ -][a-z]{4}[ -][a-z]{4}[ -][a-z]{4})\b/.exec(await shown.innerText())?.[1];
  expect(secret, "the new app password is shown").toBeTruthy();
  await shown.getByRole("button", { name: "I have copied it" }).click();
  return secret!;
}

/** Revokes every app password of the person; returns when the last revocation was confirmed. */
async function revokeAppPasswords(security: Page): Promise<number> {
  await security.reload();
  const none = security.getByText("No app passwords");
  const revoke = security.getByRole("button", { name: "Revoke" });
  await expect(none.or(revoke.first())).toBeVisible(); // the list loads after the page
  let at = Date.now();
  while (!(await none.isVisible())) {
    const left = await revoke.count();
    await revoke.first().click();
    at = (await confirmIfAsked(security)) ?? Date.now();
    await expect.poll(async () => (await none.isVisible()) || (await revoke.count()) < left).toBe(true);
  }
  return at;
}

/** A minimal IMAP client: enough to sign in, sit in IDLE and notice when the server closes the connection. */
class Imap {
  private buffer = "";
  private constructor(private readonly socket: TLSSocket, readonly closed: Promise<number>) {
    socket.setEncoding("utf8");
    socket.on("data", (d: string) => (this.buffer += d));
  }

  static async open(): Promise<Imap> {
    let markClosed: (t: number) => void = () => undefined;
    const closed = new Promise<number>((r) => (markClosed = r));
    const socket = tlsConnect({ host: "127.0.0.1", port: imapPort, servername: "imap.bluemail.test", ca: imapCa, checkServerIdentity: () => undefined });
    socket.on("close", () => markClosed(Date.now()));
    socket.on("error", () => undefined);
    const imap = new Imap(socket, closed);
    await imap.until(/^\* OK/m);
    return imap;
  }

  async until(pattern: RegExp, timeoutMs = 15_000): Promise<string> {
    const end = Date.now() + timeoutMs;
    while (!pattern.test(this.buffer)) {
      if (Date.now() > end) throw new Error(`IMAP: no ${pattern} in ${JSON.stringify(this.buffer.slice(-300))}`);
      await new Promise((r) => setTimeout(r, 50));
    }
    const out = this.buffer;
    this.buffer = "";
    return out;
  }

  /** Tagged command; returns OK, NO or BAD. */
  async command(tag: string, line: string): Promise<string> {
    this.socket.write(`${tag} ${line}\r\n`);
    const reply = await this.until(new RegExp(`^${tag} (OK|NO|BAD)`, "m"));
    return new RegExp(`^${tag} (OK|NO|BAD)`, "m").exec(reply)![1];
  }

  async idle(): Promise<void> {
    this.socket.write("i IDLE\r\n");
    await this.until(/^\+/m);
  }

  close(): void {
    this.socket.destroy();
  }
}

const quoted = (s: string) => `"${s.replace(/\\/g, "\\\\").replace(/"/g, '\\"')}"`;

async function imapSignIn(email: string, password: string): Promise<{ imap: Imap; result: string }> {
  const imap = await Imap.open();
  const result = await imap.command("a", `LOGIN ${quoted(email)} ${quoted(password)}`);
  return { imap, result };
}

/** Milliseconds until the web session of the page is refused (401), polling the API. */
async function msUntilWebRefused(page: Page, from: number): Promise<number> {
  for (;;) {
    const status = await page.evaluate(() => fetch("/api/v1/me").then((r) => r.status));
    if (status === 401) return Date.now() - from;
    if (Date.now() - from > 15_000) return Number.POSITIVE_INFINITY;
    await page.waitForTimeout(200);
  }
}

test.describe("BlueID (docs/13 mandatory e2e)", () => {
  test.skip(!enabled, "set BM_E2E_BLUEID=1 with the BlueID dev and BlueMail in blueid mode running");
  test.describe.configure({ mode: "serial" });

  let pinned: Browser;
  test.beforeAll(async ({ browser }) => {
    pinned = await browser.browserType().launch({
      channel: "chrome",
      args: [`--host-resolver-rules=MAP ${blueIdHost} 127.0.0.1`, `--ignore-certificate-errors-spki-list=${await servedSpkiPins()}`],
    });
  });
  test.afterAll(async () => pinned?.close());

  test("(1) admin@bluemail.test signs in through BlueID and the browser holds no token", async ({}, info) => {
    test.skip(info.project.name !== "desktop", "one run is enough");
    const { context, page } = await mailSession(pinned, tenantAdmin);
    await expect(page.locator("main")).toBeVisible();
    const cookies = await context.cookies(webUrl);
    expect(cookies.find((c) => c.name === "__Host-bm_session")).toMatchObject({ httpOnly: true, secure: true, sameSite: "Lax" });
    const stored = await page.evaluate(() => JSON.stringify({ ...sessionStorage, ...localStorage }) + document.cookie);
    expect(stored).not.toContain("eyJ");
    const me = await page.evaluate(() => fetch("/api/v1/me").then((r) => r.json()));
    expect(me.data.email).toBe(tenantAdmin);
    await context.close();
  });

  test("(2)(4) app password works; disabling the person cuts web and IMAP in < 5 s; a revoked app password is refused", async ({}, info) => {
    test.skip(info.project.name !== "desktop", "one run is enough");
    const user = "emma.smith@bluemail.test";
    const name = "Emma Smith";
    const admin = await portalPage(pinned, tenantAdmin, "/portal/admin/users");
    let security = await portalPage(pinned, user, "/portal/security");
    const opened: Imap[] = [];
    try {
      await revokeAppPasswords(security); // leftovers of a failed run
      const web = await mailSession(pinned, user);
      const secret = await createAppPassword(security, `e2e ${Date.now()}`);

      // (4) the app password signs in to IMAP.
      const first = await imapSignIn(user, secret);
      opened.push(first.imap);
      expect(first.result).toBe("OK");
      expect(await first.imap.command("s", "SELECT INBOX")).toBe("OK");
      await first.imap.idle();

      // (2) BlueID disables the person: the web session and the open IMAP connection end within 5 s.
      const disabledAt = await setEnabled(admin, name, false);
      const [webMs, imapClosedAt] = await Promise.all([
        msUntilWebRefused(web.page, disabledAt),
        Promise.race([first.imap.closed, new Promise<number>((r) => setTimeout(() => r(Number.POSITIVE_INFINITY), 15_000))]),
      ]);
      console.log(`disable -> web refused after ${webMs} ms, IMAP closed after ${imapClosedAt - disabledAt} ms`);
      expect(webMs, "web session refused (ms)").toBeLessThan(cutWithinMs);
      expect(imapClosedAt - disabledAt, "IMAP connection closed (ms)").toBeLessThan(cutWithinMs);
      await setEnabled(admin, name, true);
      await web.context.close();

      // (4) revoked at the portal: the open connection ends and the password no longer signs in.
      const second = await imapSignIn(user, secret);
      opened.push(second.imap);
      expect(second.result, "enabled again, the app password still works").toBe("OK");
      await second.imap.idle();
      security = await portalPage(pinned, user, "/portal/security"); // disabling ended the earlier BlueID session
      const revokedAt = await revokeAppPasswords(security);
      const closedAt = await Promise.race([second.imap.closed, new Promise<number>((r) => setTimeout(() => r(Number.POSITIVE_INFINITY), 15_000))]);
      console.log(`app password revoked -> IMAP closed after ${closedAt - revokedAt} ms`);
      expect(closedAt - revokedAt, "IMAP connection of the revoked app password closed (ms)").toBeLessThan(cutWithinMs);
      const third = await imapSignIn(user, secret);
      opened.push(third.imap);
      expect(third.result, "a revoked app password is refused").toBe("NO");
    } finally {
      opened.forEach((i) => i.close());
      if ((await admin.locator("tr", { hasText: name }).first().innerText().catch(() => "")).includes("Disabled")) {
        await setEnabled(admin, name, true);
      }
      await revokeAppPasswords(await portalPage(pinned, user, "/portal/security")).catch(() => undefined);
    }
  });

  test("(3) taking mail.standard away locks the mailbox; giving it back unlocks it", async ({}, info) => {
    test.skip(info.project.name !== "desktop", "one run is enough");
    const user = "wei.kim@bluemail.test";
    const name = "Wei Kim";
    const admin = await portalPage(pinned, tenantAdmin, "/portal/admin/users");
    try {
      await setMailLicence(admin, name, true);
      const web = await mailSession(pinned, user);
      const labels = () => web.page.evaluate(() => fetch("/api/v1/mail/labels").then(async (r) => `${r.status} ${await r.text()}`));
      await expect.poll(labels, { timeout: 10_000 }).toMatch(/^200 /);

      await setMailLicence(admin, name, false);
      await expect.poll(labels, { timeout: cutWithinMs }).toMatch(/^403 .*mailbox_locked/);

      await setMailLicence(admin, name, true);
      await expect.poll(labels, { timeout: 10_000 }).toMatch(/^200 /);
      await web.context.close();
    } finally {
      await setMailLicence(admin, name, true);
    }
  });
});
