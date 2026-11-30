import { execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { defineConfig } from "@playwright/test";

// Runs against the dev stack (scripts/dev-run.sh api, vite on BM_WEB_URL, compose for mail) and the BlueID dev (BlueID docs/12):
// sign-in is BlueID's (docs/13). The browser reaches id.blue.test without a hosts line and trusts exactly the certificates the
// BlueID dev serves (SPKI pins read here from the live connection).
// Uses the installed Chrome (channel "chrome"), so no browser download is needed; BM_E2E_BROWSER=chromium for CI.
const channel = process.env.BM_E2E_BROWSER === "chromium" ? undefined : "chrome";
const pins = execFileSync(process.execPath, [fileURLToPath(new URL("./blueid-pins.cjs", import.meta.url))], { encoding: "utf8" }).trim();

export default defineConfig({
  testDir: "./specs",
  timeout: 180_000,
  expect: { timeout: 15_000 },
  fullyParallel: false,
  workers: 1,
  retries: 0,
  reporter: [["list"], ["html", { outputFolder: "out/report", open: "never" }]],
  outputDir: "out/results",
  use: {
    baseURL: process.env.BM_WEB_URL ?? "http://localhost:5173",
    channel,
    launchOptions: { args: ["--host-resolver-rules=MAP id.blue.test 127.0.0.1", ...(pins ? [`--ignore-certificate-errors-spki-list=${pins}`] : [])] },
    locale: "vi-VN",
    timezoneId: "Asia/Ho_Chi_Minh",
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
  projects: [
    { name: "desktop", use: { viewport: { width: 1366, height: 768 } } },
    { name: "phone", use: { viewport: { width: 375, height: 812 }, isMobile: true, hasTouch: true } },
  ],
});
