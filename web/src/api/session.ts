import { config } from "../config";

/** bff mode (docs/13 3.3): whether BlueMail's session cookie still signs this browser in. */
export async function hasServerSession(): Promise<boolean> {
  const res = await fetch(config().apiBase + "/api/v1/me", { headers: { Accept: "application/json" } });
  // Only the status matters; release the body, or the browser keeps the request open (the page never goes network-idle).
  await res.body?.cancel().catch(() => undefined);
  if (res.ok) return true;
  // Only 401 is "not signed in". 403 is a person who is and may not use the mail (locked mailbox, suspended organisation): taken for
  // signed out they were sent to BlueID and back without end. Anything else is the server's trouble, not theirs (BUG-648).
  if (res.status === 401) return false;
  if (res.status === 403) return true;
  throw new Error(`session check: HTTP ${res.status}`);
}
