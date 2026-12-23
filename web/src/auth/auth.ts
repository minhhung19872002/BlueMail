import { hasServerSession } from "../api/session";
import { RecentPrefix } from "../modules/mail/search";
import { offlineMail } from "../offline/instance";

// Sign-in is BlueID's, handled by BlueMail's server as a backend-for-frontend (docs/13 3.3): this page holds no token, only
// BlueMail's HttpOnly session cookie, which the browser sends by itself.

/** The header the server asks for on writes made with the session cookie (docs/13 3.3). */
export const CsrfHeader = "X-BlueMail-Csrf";

/** Whether this browser is signed in to BlueMail. */
export async function currentUser(): Promise<boolean> {
  return hasServerSession();
}

/** Headers for a request: the CSRF header on writes (the cookie goes by itself). */
export async function requestHeaders(method: string): Promise<Record<string, string>> {
  return ["GET", "HEAD", "OPTIONS"].includes(method.toUpperCase()) ? {} : { [CsrfHeader]: "1" };
}

/**
 * The claims demand of a 401 insufficient_claims (contract 7.6), to pass back to BlueID so it asks the person to sign in
 * again; null for any other 401.
 */
export function claimsDemand(wwwAuthenticate: string | null): string | null {
  if (!wwwAuthenticate || !/error="insufficient_claims"/.test(wwwAuthenticate)) return null;
  const m = /claims="([A-Za-z0-9_-]+)"/.exec(wwwAuthenticate);
  return m?.[1] ?? null;
}

/** Goes to BlueID through BlueMail's server and comes back to this page. */
export function signIn(uiLocale?: string, claims?: string | null): Promise<void> {
  const q = new URLSearchParams({ returnTo: window.location.pathname + window.location.search });
  if (claims) q.set("claims", claims);
  if (uiLocale) q.set("ui_locales", uiLocale);
  window.location.assign("/signin?" + q.toString());
  return new Promise(() => undefined); // the page is leaving
}

/** What says something about the person's mail leaves the device: recent searches (BUG-531), names of files not wholly uploaded (tus, BUG-537). */
function forgetTraces(): void {
  try {
    for (const key of Object.keys(localStorage)) if (key.startsWith(RecentPrefix) || key.startsWith("tus::")) localStorage.removeItem(key);
  } catch {
    // storage disabled: nothing was kept
  }
}

/** Ends the BlueMail session and the BlueID one. */
export async function signOut(): Promise<void> {
  forgetTraces();
  await offlineMail.wipe(); // nothing of the offline copy stays on the device (D32)
  window.location.assign("/signout");
  return new Promise(() => undefined);
}
