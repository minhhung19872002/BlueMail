import { expect, test } from "@playwright/test";
import { signIn, tag } from "./helpers";

// P10-18 (docs/06): the cloud migration against a real Microsoft 365 or Google Workspace TEST tenant (never the company's).
// Skipped unless BM_E2E_MIGRATION is M365 or GOOGLE. It reads the source only (the connection is read-only by design), moves one or
// two test mailboxes into BlueMail dev mailboxes, runs the batch again to see that nothing is doubled, prints the per-person report,
// then deletes the batch and the connection (which erases the stored secret). Secrets come from the environment and are never printed.
//
//   M365:   BM_E2E_MIGRATION=M365 BM_E2E_M365_DIRECTORY=<tenant id> BM_E2E_M365_CLIENT=<app id> BM_E2E_M365_SECRET=<client secret>
//   Google: BM_E2E_MIGRATION=GOOGLE BM_E2E_GOOGLE_KEY_FILE=<service account key .json>
//   Both:   BM_E2E_MIGRATION_PEOPLE="source1@test-tenant,minh.jensen@bluemail.test;source2@test-tenant,emma.smith@bluemail.test"
//           (optional BM_E2E_MIGRATION_WORKLOADS=MAIL,CALENDAR,CONTACTS,RULES,SIGNATURES)
//   cd tests/e2e && npx playwright test specs/migration-real.spec.ts --project desktop
const kind = process.env.BM_E2E_MIGRATION;
const people = (process.env.BM_E2E_MIGRATION_PEOPLE ?? "").split(";").map((p) => p.split(",").map((x) => x.trim()))
  .filter((p) => p.length === 2 && p[0] && p[1]).map(([source, target]) => ({ source, target }));
const workloads = (process.env.BM_E2E_MIGRATION_WORKLOADS ?? "MAIL,CALENDAR,CONTACTS,RULES,SIGNATURES").split(",").map((w) => w.trim());

async function connectionBody(): Promise<Record<string, unknown>> {
  if (kind === "M365") {
    return { kind, directoryId: process.env.BM_E2E_M365_DIRECTORY, clientId: process.env.BM_E2E_M365_CLIENT, secret: process.env.BM_E2E_M365_SECRET };
  }
  const { readFile } = await import("node:fs/promises");
  return { kind: "GOOGLE", serviceAccountKey: await readFile(process.env.BM_E2E_GOOGLE_KEY_FILE ?? "", "utf8") };
}

test("cloud migration against a real test tenant (P10-18)", async ({ page }) => {
  test.skip(kind !== "M365" && kind !== "GOOGLE", "set BM_E2E_MIGRATION=M365|GOOGLE with a TEST tenant's app (see the header)");
  test.skip(people.length === 0, "set BM_E2E_MIGRATION_PEOPLE=source,target;...");
  test.setTimeout(60 * 60_000);
  await signIn(page, "admin@bluemail.test", "/admin/migration");

  // Calls the admin API with the page's session; answers come back without the secret, so they are safe to print.
  const call = (method: string, path: string, body?: unknown) => page.evaluate(async ({ method, path, body }) => {
    const r = await fetch(`/api/v1/admin/migration${path}`, {
      method, headers: { "Content-Type": "application/json", "X-BlueMail-Csrf": "1" }, body: body === undefined ? undefined : JSON.stringify(body),
    });
    const text = await r.text();
    return { status: r.status, json: text ? JSON.parse(text) : null };
  }, { method, path, body });

  const name = `P10-18 ${kind} ${tag()}`;
  const created = await call("POST", "/connections", { ...(await connectionBody()), name });
  expect(created.status, JSON.stringify(created.json?.errors ?? created.json?.title)).toBe(200);
  const connId: string = created.json.data.id;
  let batchId: string | null = null;
  try {
    const check = await call("POST", `/connections/${connId}/check`, { testAddress: people[0].source });
    console.log("check:", JSON.stringify(check.json.data.check));
    expect(check.json.data.check.signedIn, "the app signs in").toBe(true);

    const batch = await call("POST", "/batches", { connectionId: connId, name, workloads, users: people });
    expect(batch.status, JSON.stringify(batch.json?.errors ?? batch.json?.title)).toBe(200);
    batchId = batch.json.data.batch.id;
    const wait = async () => {
      for (;;) {
        const d = (await call("GET", `/batches/${batchId}`)).json.data;
        if (d.batch.status !== "RUNNING" && d.batch.status !== "NOT_STARTED") return d;
        await page.waitForTimeout(5_000);
      }
    };
    const first = await wait();
    for (const u of first.users) console.log("first run:", u.sourceAddress, u.status, u.error ?? "", `mail ${u.imported}/${u.skipped}/${u.failed}`, JSON.stringify(u.report));
    expect(first.batch.status, "every person finished").toBe("DONE");

    // A second run straight after: nothing new at the source, so nothing is imported or doubled.
    expect((await call("POST", `/batches/${batchId}/run`)).status).toBe(200);
    const second = await wait();
    for (const u of second.users) {
      console.log("second run:", u.sourceAddress, `mail ${u.imported}/${u.skipped}/${u.failed}`, JSON.stringify(u.report.workloads));
      expect(u.imported, `${u.sourceAddress}: no mail moved twice`).toBe(0);
      for (const [w, c] of Object.entries(u.report.workloads as Record<string, { imported: number }>)) {
        expect(c.imported, `${u.sourceAddress} ${w}: nothing created twice`).toBe(0);
      }
    }
  } finally {
    if (batchId) await call("DELETE", `/batches/${batchId}`);
    await call("DELETE", `/connections/${connId}`); // also erases the stored secret
  }
});
