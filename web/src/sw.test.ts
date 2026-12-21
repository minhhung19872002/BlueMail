import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

type Handler = (event: unknown) => void;

/** Loads public/sw.js with a fake worker scope and returns what each GET does: answered by the worker, and what it cached. */
function worker() {
  const handlers: Record<string, Handler> = {};
  const stored: string[] = [];
  const cache = {
    put: (key: Request | string) => {
      stored.push(typeof key === "string" ? key : new URL(key.url).pathname);
      return Promise.resolve();
    },
    match: () => Promise.resolve(undefined),
    addAll: () => Promise.resolve(),
  };
  const scope = {
    location: { origin: "https://mail.example.test" },
    addEventListener: (type: string, h: Handler) => (handlers[type] = h),
    skipWaiting: () => Promise.resolve(),
    clients: { claim: () => Promise.resolve() },
  };
  const caches = { open: () => Promise.resolve(cache), keys: () => Promise.resolve([]), match: () => Promise.resolve(undefined) };
  const fetchPage = () => Promise.resolve(new Response("<html>page</html>", { status: 200, headers: { "Content-Type": "text/html" } }));
  new Function("self", "caches", "fetch", readFileSync(join(__dirname, "..", "public", "sw.js"), "utf8"))(scope, caches, fetchPage);

  return async (path: string, mode: RequestMode = "navigate") => {
    let answered: Promise<unknown> | null = null;
    handlers.fetch!({
      request: { method: "GET", url: "https://mail.example.test" + path, mode },
      respondWith: (p: Promise<unknown>) => (answered = p),
    });
    if (answered) await answered;
    await new Promise((r) => setTimeout(r, 0));
    return { answered: answered !== null, stored: [...stored] };
  };
}

describe("service worker", () => {
  it("keeps the app's pages as the shell", async () => {
    const get = worker();
    expect(await get("/mail/inbox")).toEqual({ answered: true, stored: ["/"] });
  });

  it("never keeps a page the server makes (BUG-356)", async () => {
    // Pages of the API on the same origin: the jobs dashboard lists jobs and their data; kept as "/", it stayed on the
    // device after sign-out and was shown offline in place of the app.
    for (const path of ["/hangfire", "/hangfire/jobs/succeeded", "/signin?returnTo=%2F", "/signout", "/blueid/events", "/blueadmin/v1/health",
      "/.well-known/mta-sts.txt", "/autodiscover/autodiscover.xml", "/Autodiscover/Autodiscover.xml", "/mail/config-v1.1.xml", "/hubs/mail"]) {
      const get = worker();
      expect(await get(path), path).toEqual({ answered: false, stored: [] });
    }
  });
});
