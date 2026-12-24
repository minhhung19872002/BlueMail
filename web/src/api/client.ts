import i18n from "i18next";
import { claimsDemand, requestHeaders, signIn } from "../auth/auth";
import { config } from "../config";
import { offlineMail } from "../offline/instance";
import { withMailbox } from "../store/mailbox";

// All HTTP calls go through this module (PROMPT 12): it adds the bearer token, unwraps the
// { success, data } envelope and turns problem responses into ApiError with a stable code.

export interface ApiFieldError {
  field: string;
  code: string;
  message: string;
}

export class ApiError extends Error {
  /** What to show: the reason of the first refused field, not only "some fields are not valid" (BUG-644). */
  public readonly title: string;

  constructor(
    public readonly status: number,
    public readonly code: string,
    title: string,
    public readonly fieldErrors: ApiFieldError[] = [],
  ) {
    const shown = (code === "validation_failed" && fieldErrors[0]?.message) || title;
    super(shown);
    this.title = shown;
  }
}

interface Envelope<T> {
  success: boolean;
  data: T;
}

interface Problem {
  code?: string;
  title?: string;
  errors?: ApiFieldError[];
}

/** Offline mail (D32): the answer from this device's copy, or "offline" when the copy does not hold it. */
async function fromCopy<T>(method: string, path: string, body: unknown): Promise<T> {
  const value = method === "GET" ? await offlineMail.read(path) : await offlineMail.write(method, path, body);
  if (value === undefined) throw new ApiError(0, "offline", i18n.t("offline.needsConnection")); // shown as it is by many pages: an empty notice before (BUG-603)
  return value as T;
}

interface Scope {
  /** Always the server (the offline copy's own sync); otherwise the copy answers while the server cannot be reached. */
  network?: boolean;
  /** The mailbox meant (null: the person's own); not given: the one open now. */
  mailbox?: string | null;
}

async function request<T>(method: string, path: string, body?: unknown, { network = false, mailbox }: Scope = {}): Promise<T> {
  path = withMailbox(path, mailbox);
  const headers: Record<string, string> = { Accept: "application/json", ...(await requestHeaders(method)) };
  if (body !== undefined) headers["Content-Type"] = "application/json";

  const copy = !network && offlineMail.usable;
  if (copy && !navigator.onLine) {
    offlineMail.setOffline(true);
    return fromCopy<T>(method, path, body);
  }
  let res: Response;
  try {
    res = await fetch(config().apiBase + path, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch (e) {
    if (!copy) throw e;
    offlineMail.setOffline(true);
    return fromCopy<T>(method, path, body);
  }
  if (!network) offlineMail.setOffline(false);

  if (res.status === 401) {
    // The session ended (signed out elsewhere, revoked at BlueID): the offline copy goes with it. The body is not needed: release it.
    await res.body?.cancel().catch(() => undefined);
    await offlineMail.endSession();
    // A revoked token (contract 7.6) sends the person back to BlueID with what the API demands.
    await signIn(undefined, claimsDemand(res.headers.get("WWW-Authenticate")));
    throw new ApiError(401, "unauthenticated", "");
  }

  const text = await res.text();
  const json: unknown = text ? JSON.parse(text) : null;
  if (!res.ok) {
    const p = (json ?? {}) as Problem;
    throw new ApiError(res.status, p.code ?? "http_" + res.status, p.title ?? res.statusText, p.errors ?? []);
  }
  const data = (json as Envelope<T>).data;
  if (copy && method === "GET") void offlineMail.remember(path, data);
  return data;
}

/** Binary content with the bearer token (e.g. preview of an uploaded inline image). */
async function blob(path: string, mailbox?: string | null): Promise<Blob> {
  const res = await fetch(config().apiBase + withMailbox(path, mailbox), { headers: await requestHeaders("GET") });
  if (!res.ok) {
    await res.body?.cancel().catch(() => undefined);
    throw new ApiError(res.status, "http_" + res.status, res.statusText);
  }
  return res.blob();
}

/** A signed content link (attachment view/download): the token in the URL is the permission, no header needed. */
export async function signedBlob(url: string): Promise<Blob> {
  const res = await fetch(url);
  if (!res.ok) {
    await res.body?.cancel().catch(() => undefined);
    throw new ApiError(res.status, "http_" + res.status, res.statusText);
  }
  return res.blob();
}

/** multipart/form-data upload (e.g. a Gmail filter export); same envelope and errors as JSON calls. */
async function form<T>(path: string, data: FormData, method: "POST" | "PUT" = "POST"): Promise<T> {
  path = withMailbox(path);
  const res = await fetch(config().apiBase + path, { method, body: data, headers: await requestHeaders(method) });
  const text = await res.text();
  const json: unknown = text ? JSON.parse(text) : null;
  if (!res.ok) {
    const p = (json ?? {}) as Problem;
    throw new ApiError(res.status, p.code ?? "http_" + res.status, p.title ?? res.statusText, p.errors ?? []);
  }
  return (json as Envelope<T>).data;
}

let lastWrite: { key: string; answer: Promise<unknown> } | null = null;

/**
 * A double click on "Save" made two contacts, two tasks, two holds: while a POST is under way and nothing else was changed since, the
 * same one again gets its answer (BUG-611). Only the last change counts: star, unstar, star are three. New drafts are never shared:
 * two empty windows are two messages.
 */
function change<T>(method: string, path: string, body?: unknown): Promise<T> {
  const key = method + " " + withMailbox(path) + " " + JSON.stringify(body);
  if (method === "POST" && lastWrite?.key === key && !path.startsWith("/api/v1/mail/drafts")) return lastWrite.answer as Promise<T>;
  const answer = request<T>(method, path, body);
  const mine = { key, answer };
  lastWrite = mine;
  const done = () => { if (lastWrite === mine) lastWrite = null; };
  answer.then(done, done);
  return answer;
}

const within = (scope: Scope) => ({
  get: <T>(path: string) => request<T>("GET", path, undefined, scope),
  post: <T>(path: string, body: unknown) => request<T>("POST", path, body, scope),
  delete: <T>(path: string) => request<T>("DELETE", path, undefined, scope),
  blob: (path: string) => blob(path, scope.mailbox),
});

/**
 * Calls that must reach the server (the offline copy's sync and replay). The copy is of the person's own mailbox: with a shared one
 * open, its mail was copied as the person's, and what they wrote offline was saved in the shared mailbox (BUG-538).
 */
export const network = within({ network: true, mailbox: null });

/** Calls for one mailbox whatever is open when they are made (null: the person's own). */
export const apiFor = (mailbox: string | null) => within({ mailbox });

export const api = {
  blob,
  form,
  get: <T>(path: string) => request<T>("GET", path),
  post: <T>(path: string, body: unknown) => change<T>("POST", path, body),
  put: <T>(path: string, body: unknown) => change<T>("PUT", path, body),
  patch: <T>(path: string, body: unknown) => change<T>("PATCH", path, body),
  delete: <T>(path: string) => change<T>("DELETE", path),
};
