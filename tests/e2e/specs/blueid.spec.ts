import { createHash, X509Certificate } from "node:crypto";
import { connect, type PeerCertificate } from "node:tls";
import { expect, test } from "@playwright/test";

// docs/13 mandatory e2e against the real BlueID dev (BlueID docs/12): BlueMail API with BM_IDENTITY=blueid (scripts/dev-run.sh),
// vite on 5173 with config.json "auth": "bff". Run with BM_E2E_BLUEID=1. The browser reaches id.blue.test without a hosts line
// (Chrome host resolver rule) and trusts exactly the certificates the BlueID dev Caddy serves (SPKI pins taken from the live
// connection) - certificate checking stays on for everything else.
const enabled = process.env.BM_E2E_BLUEID === "1";
const blueIdHost = "id.blue.test";
const blueIdPort = 54443;
const samplePassword = process.env.BM_E2E_BLUEID_PASSWORD ?? "Sample-User-Pass-2026"; // BlueID docs/12 section 5 (dev only)

/** base64 SHA-256 of the SubjectPublicKeyInfo of every certificate the server sends (Chrome's --ignore-certificate-errors-spki-list). */
async function servedSpkiPins(): Promise<string> {
  const chain = await new Promise<PeerCertificate>((resolve, reject) => {
    const s = connect({ host: "127.0.0.1", port: blueIdPort, servername: blueIdHost, rejectUnauthorized: false }, () => {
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

test.describe("BlueID sign-in (docs/13)", () => {
  test.skip(!enabled, "set BM_E2E_BLUEID=1 with the BlueID dev and BlueMail in blueid mode running");

  test.use({ locale: "en-GB" });

  test("admin@bluemail.test signs in through BlueID and the browser holds no token", async ({ browser }, info) => {
    test.skip(info.project.name !== "desktop", "one run is enough");
    const pins = await servedSpkiPins();
    const pinned = await browser.browserType().launch({
      channel: "chrome",
      args: [`--host-resolver-rules=MAP ${blueIdHost} 127.0.0.1`, `--ignore-certificate-errors-spki-list=${pins}`],
    });
    try {
      const context = await pinned.newContext({ baseURL: info.project.use.baseURL, locale: "en-GB" });
      const page = await context.newPage();
      await page.goto("/mail/inbox");
      await page.waitForURL((u) => u.hostname === blueIdHost, { timeout: 30_000 });
      await page.locator("#UserName").fill("admin@bluemail.test");
      await page.getByRole("button", { name: "Next" }).click();
      await page.locator("input[type=password]:visible").first().fill(samplePassword);
      await page.locator("button[type=submit]:visible").first().click();
      await page.waitForURL((u) => u.port === "5173" && u.pathname.startsWith("/mail"), { timeout: 30_000 });
      await expect(page.locator("main")).toBeVisible();

      // BFF: only BlueMail's HttpOnly cookie, nothing readable by scripts, no token in storage.
      const cookies = await context.cookies("http://localhost:5173");
      expect(cookies.find((c) => c.name === "__Host-bm_session")).toMatchObject({ httpOnly: true, secure: true, sameSite: "Lax" });
      const stored = await page.evaluate(() => JSON.stringify({ ...sessionStorage, ...localStorage }) + document.cookie);
      expect(stored).not.toContain("eyJ");
      const me = await page.evaluate(() => fetch("/api/v1/me").then((r) => r.json()));
      expect(me.data.email).toBe("admin@bluemail.test");
    } finally {
      await pinned.close();
    }
  });
});
