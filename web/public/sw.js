// BlueMail service worker (PWA, Phase 13). Offline: the app shell opens from the cache; mail itself is never cached here
// (no API responses, no attachments, nothing per user in Cache Storage). Offline mail (D32) is the app's own encrypted
// copy in IndexedDB, which this worker never sees.
// - /assets/* are content-hashed by Vite: cache first, kept until a new version replaces the cache.
// - navigations and /config.json (public settings, the same for everyone): network first, the cached copy when offline.
// - everything else (API, hubs, identity, signed links): straight to the network.
// v2: v1 kept any page navigated to as the shell, also pages the server makes (BUG-356); a new version drops that cache.
const VERSION = "bm-shell-v2";
const SHELL = ["/", "/manifest.webmanifest", "/icons/icon-192.png", "/icons/icon-512.png"];
// Pages of the API on this origin (deploy/vm/bluemail.caddy): never the shell. The jobs dashboard lists jobs and their data;
// kept as "/", it stayed on the device after sign-out and was shown offline in place of the app (BUG-356).
const SERVER = ["/api/", "/auth/", "/hubs/", "/hangfire", "/signin", "/signout", "/blueid/", "/blueadmin/", "/.well-known/", "/autodiscover/",
  "/Autodiscover/", "/mail/config-v1.1.xml"];

self.addEventListener("install", (event) => {
  event.waitUntil(caches.open(VERSION).then((c) => c.addAll(SHELL)).then(() => self.skipWaiting()));
});

self.addEventListener("activate", (event) => {
  event.waitUntil(
    caches.keys()
      .then((keys) => Promise.all(keys.filter((k) => k !== VERSION).map((k) => caches.delete(k))))
      .then(() => self.clients.claim()),
  );
});

self.addEventListener("fetch", (event) => {
  const req = event.request;
  if (req.method !== "GET") return;
  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;

  if (url.pathname.startsWith("/assets/")) {
    event.respondWith(
      caches.open(VERSION).then(async (cache) => {
        const hit = await cache.match(req);
        if (hit) return hit;
        const res = await fetch(req);
        if (res.ok) cache.put(req, res.clone());
        return res;
      }),
    );
    return;
  }

  if (url.pathname === "/config.json") {
    event.respondWith(
      fetch(req)
        .then((res) => {
          if (res.ok) {
            const copy = res.clone();
            caches.open(VERSION).then((c) => c.put("/config.json", copy));
          }
          return res;
        })
        .catch(() => caches.match("/config.json").then((hit) => hit ?? Response.error())),
    );
    return;
  }

  if (req.mode === "navigate" && !SERVER.some((p) => url.pathname.startsWith(p))) {
    event.respondWith(
      fetch(req)
        .then((res) => {
          if (res.ok) caches.open(VERSION).then((c) => c.put("/", res.clone()));
          return res;
        })
        .catch(() => caches.match("/")),
    );
  }
});
