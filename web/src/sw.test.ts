import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

type Handler = (event: unknown) => void;

/** Loads public/sw.js with a fake worker scope and returns what each GET does: answered by the worker, and what it cached. */
function worker(page: { html: string } = { html: "<html>page</html>" }) {
  const handlers: Record<string, Handler> = {};
  const stored: string[] = [];
  const kept = new Map<string, string>();
  const name = (key: Request | string) => (typeof key === "string" ? key : new URL(key.url).pathname);
  const cache = {
    put: async (key: Request | string, res: Response) => {
      const text = await res.text();
      stored.push(name(key));
      kept.set(name(key), text);
    },
    match: (key: Request | string) => Promise.resolve(kept.has(name(key)) ? new Response(kept.get(name(key))) : undefined),
    keys: () => Promise.resolve([...kept.keys()].map((p) => ({ url: "https://mail.example.test" + p }))),
    delete: (key: Request | string) => Promise.resolve(kept.delete(name(key))),
    addAll: () => Promise.resolve(),
  };
  const scope = {
    location: { origin: "https://mail.example.test" },
    addEventListener: (type: string, h: Handler) => (handlers[type] = h),
    skipWaiting: () => Promise.resolve(),
    clients: { claim: () => Promise.resolve() },
  };
  const caches = { open: () => Promise.resolve(cache), keys: () => Promise.resolve([]), match: () => Promise.resolve(undefined) };
  // As the web server: a script that is no longer there is answered with the app's page.
  const fetchPage = (r: Request | string) => {
    const path = name(r);
    const script = path.startsWith("/assets/") && !path.includes("gone");
    return Promise.resolve(new Response(script ? "code of " + path : page.html, { status: 200, headers: { "Content-Type": script ? "text/javascript" : "text/html" } }));
  };
  new Function("self", "caches", "fetch", readFileSync(join(__dirname, "..", "public", "sw.js"), "utf8"))(scope, caches, fetchPage);

  const get = async (path: string, mode: RequestMode = "navigate") => {
    let answered: Promise<unknown> | null = null;
    const work: Promise<unknown>[] = [];
    handlers.fetch!({
      request: { method: "GET", url: "https://mail.example.test" + path, mode },
      // As a browser: the page reads the answer at once.
      respondWith: (p: Promise<Response>) => (answered = p.then((res) => res.text())),
      waitUntil: (p: Promise<unknown>) => work.push(p),
    });
    if (answered) await answered;
    await Promise.all(work);
    await new Promise((r) => setTimeout(r, 0));
    return { answered: answered !== null, stored: [...stored] };
  };
  return Object.assign(get, { kept, handlers });
}

describe("service worker", () => {
  it("keeps the app's pages as the shell", async () => {
    const get = worker();
    expect(await get("/mail/inbox")).toEqual({ answered: true, stored: ["/"] });
  });

  it("keeps the newest version of the app with the files it needs, also from the first visit (BUG-534)", async () => {
    const page = { html: '<script src="/assets/app-1.js"></script>' };
    const get = worker(page);
    let installed: Promise<unknown> = Promise.resolve();
    get.handlers.install!({ waitUntil: (p: Promise<unknown>) => (installed = p) });
    await installed;
    expect(get.kept.get("/assets/app-1.js")).toBe("code of /assets/app-1.js");
    page.html = '<script src="/assets/app-2.js"></script><link href="/assets/app-2.css">';
    await get("/mail/inbox");
    expect(get.kept.get("/")).toBe(page.html);
    expect([...get.kept.keys()]).toEqual(expect.arrayContaining(["/assets/app-2.js", "/assets/app-2.css"]));
  });

  it("does not keep the app's page in place of a script that is gone, and keeps a bounded number of files (BUG-534)", async () => {
    const get = worker();
    await get("/assets/gone.js", "cors");
    expect(get.kept.has("/assets/gone.js")).toBe(false);
    for (let i = 0; i < 600; i++) get.kept.set(`/assets/old-${i}.js`, "x");
    await get("/mail/inbox");
    expect([...get.kept.keys()].filter((k) => k.startsWith("/assets/")).length).toBeLessThanOrEqual(400);
    expect(get.kept.has("/assets/old-599.js")).toBe(true);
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
