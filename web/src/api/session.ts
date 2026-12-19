import { config } from "../config";

/** bff mode (docs/13 3.3): whether BlueMail's session cookie still signs this browser in. */
export async function hasServerSession(): Promise<boolean> {
  const res = await fetch(config().apiBase + "/api/v1/me", { headers: { Accept: "application/json" } });
  // Only the status matters; release the body, or the browser keeps the request open (the page never goes network-idle).
  await res.body?.cancel().catch(() => undefined);
  return res.ok;
}
