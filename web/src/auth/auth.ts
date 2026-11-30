import { UserManager, WebStorageStateStore, type User } from "oidc-client-ts";
import { hasServerSession } from "../api/session";
import { config } from "../config";

// Sign-in through BlueID with authorization code + PKCE (oidc-client-ts). Tokens live in sessionStorage,
// never in a cookie readable by mail content; the API is called with the bearer access token.
let manager: UserManager | null = null;

function userManager(): UserManager {
  if (!manager) {
    const origin = window.location.origin;
    manager = new UserManager({
      authority: config().identityUrl,
      client_id: "bluemail-web",
      redirect_uri: `${origin}/auth/callback`,
      post_logout_redirect_uri: `${origin}/`,
      response_type: "code",
      scope: "openid email profile offline_access bluemail-api",
      automaticSilentRenew: true,
      userStore: new WebStorageStateStore({ store: window.sessionStorage }),
    });
  }
  return manager;
}

/** BlueID through BlueMail's server (docs/13 3.3): no token in this page, only BlueMail's HttpOnly session cookie. */
export const isBff = (): boolean => config().auth === "bff";

/** The header the server asks for on writes made with the session cookie (docs/13 3.3). */
export const CsrfHeader = "X-BlueMail-Csrf";

/** Whether someone is signed in (the user object in oidc mode; any truthy value in bff mode). */
export async function currentUser(): Promise<User | { bff: true } | null> {
  if (isBff()) {
    return (await hasServerSession()) ? { bff: true } : null;
  }
  const user = await userManager().getUser();
  return user && !user.expired ? user : null;
}

/** Headers for a request: the bearer token (oidc), or the CSRF header on writes (bff: the cookie goes by itself). */
export async function requestHeaders(method: string): Promise<Record<string, string>> {
  if (isBff()) {
    return ["GET", "HEAD", "OPTIONS"].includes(method.toUpperCase()) ? {} : { [CsrfHeader]: "1" };
  }
  const token = await accessToken();
  return token ? { Authorization: `Bearer ${token}` } : {};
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

export async function accessToken(): Promise<string | null> {
  if (isBff()) return null;
  const user = await userManager().getUser();
  if (!user) return null;
  if (user.expired) {
    try {
      const renewed = await userManager().signinSilent();
      return renewed?.access_token ?? null;
    } catch {
      return null;
    }
  }
  return user.access_token;
}

export function signIn(uiLocale?: string, claims?: string | null): Promise<void> {
  const returnTo = window.location.pathname + window.location.search;
  if (isBff()) {
    const q = new URLSearchParams({ returnTo });
    if (claims) q.set("claims", claims);
    window.location.assign("/signin?" + q.toString());
    return new Promise(() => undefined); // the page is leaving
  }
  return userManager().signinRedirect({
    state: { returnTo },
    extraQueryParams: uiLocale ? { ui_locales: uiLocale } : undefined,
  });
}

export async function completeSignIn(): Promise<string> {
  const user = await userManager().signinRedirectCallback();
  const state = user.state as { returnTo?: string } | undefined;
  return state?.returnTo && state.returnTo.startsWith("/") && !state.returnTo.startsWith("/auth/") ? state.returnTo : "/";
}

export function signOut(): Promise<void> {
  if (isBff()) {
    window.location.assign("/signout");
    return new Promise(() => undefined);
  }
  return userManager().signoutRedirect();
}

export async function dropLocalSession(): Promise<void> {
  if (isBff()) return; // the server ends its own session
  await userManager().removeUser();
}
