// Compose logic kept free of React so it is unit-tested (PROMPT 6.4).

import { fold } from "../mail/search";
import type { DraftAttachment, DraftState } from "./composeApi";

export interface Recipient {
  name: string | null;
  address: string;
}

/** RFC 5321/6531 mailbox, permissive on the local part (UTF-8 allowed), strict on structure. */
export function isValidAddress(address: string): boolean {
  if (address.length > 320) return false;
  const at = address.lastIndexOf("@");
  if (at <= 0 || at === address.length - 1) return false;
  const local = address.slice(0, at);
  const domain = address.slice(at + 1);
  if (local.length > 64 || /[\s<>(),;:\\"[\]]/u.test(local) || local.startsWith(".") || local.endsWith(".") || local.includes("..")) return false;
  const labels = domain.split(".");
  return labels.length >= 2 && labels.every((l) => l.length > 0 && l.length <= 63 && /^[\p{L}\p{N}](?:[\p{L}\p{N}-]*[\p{L}\p{N}])?$/u.test(l));
}

/**
 * Splits pasted text into recipients: "Name <a@b>", bare addresses, separated by comma, semicolon or newline.
 * Quoted names may contain commas.
 */
export function parseRecipients(text: string): { valid: Recipient[]; invalid: string[] } {
  const parts: string[] = [];
  let cur = "";
  let quoted = false;
  let angle = false;
  for (const ch of text) {
    if (ch === '"') quoted = !quoted;
    else if (ch === "<") angle = true;
    else if (ch === ">") angle = false;
    if (!quoted && !angle && (ch === "," || ch === ";" || ch === "\n")) {
      parts.push(cur);
      cur = "";
    } else cur += ch;
  }
  parts.push(cur);
  const valid: Recipient[] = [];
  const invalid: string[] = [];
  for (const raw of parts.map((p) => p.trim()).filter(Boolean)) {
    const m = /^(?:"?([^"<]*?)"?\s*)?<([^>]+)>$/u.exec(raw);
    const address = (m ? m[2]! : raw).trim();
    const name = m && m[1] ? m[1].trim() || null : null;
    if (isValidAddress(address)) valid.push({ name, address });
    else invalid.push(raw);
  }
  return { valid, invalid };
}

export function domainOf(address: string): string {
  return address.slice(address.lastIndexOf("@") + 1).toLowerCase();
}

export type SendWarning = "noSubject" | "missingAttachment" | "manyExternal" | "longReplyAll";

// Words people write when they mean to attach something, in the UI languages and a few common others.
const attachWords = [
  "attached", "attachment", "attaching", "enclosed", "đính kèm", "tệp kèm", "gửi kèm", "anbei", "anhang", "ci-joint", "pièce jointe",
  "adjunto", "allegato", "anexo", "添付", "附件", "첨부", "вложени", "مرفق",
];

/** Text the sender wrote, without the quoted original (so an old "attached" in the quote does not trigger). */
export function ownText(html: string): string {
  const doc = new DOMParser().parseFromString(html, "text/html");
  doc.querySelectorAll("blockquote, .bm-quote").forEach((q) => q.remove());
  return (doc.body.textContent ?? "").toLowerCase();
}

export function sendWarnings(input: {
  subject: string;
  html: string;
  attachments: number;
  recipients: Recipient[];
  ourDomains: string[];
  mode: string;
}): SendWarning[] {
  const out: SendWarning[] = [];
  if (!input.subject.trim()) out.push("noSubject");
  if (input.attachments === 0) {
    const text = ownText(input.html);
    if (attachWords.some((w) => text.includes(w))) out.push("missingAttachment");
  }
  const ours = input.ourDomains.map((d) => d.toLowerCase());
  const external = input.recipients.filter((r) => !ours.includes(domainOf(r.address))).length;
  if (external >= 25) out.push("manyExternal");
  if (input.mode === "replyAll" && input.recipients.length >= 15) out.push("longReplyAll");
  return out;
}

/** Wall-clock time in the user's zone -> UTC instant (handles DST by checking the offset at that moment). */
export function zonedToUtc(year: number, month: number, day: number, hour: number, minute: number, timeZone: string): Date {
  const guess = Date.UTC(year, month - 1, day, hour, minute);
  const offsetAt = (t: number) => {
    const parts = new Intl.DateTimeFormat("en-US", {
      timeZone, hourCycle: "h23", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit",
    }).formatToParts(new Date(t));
    const get = (k: string) => Number(parts.find((p) => p.type === k)!.value);
    return Date.UTC(get("year"), get("month") - 1, get("day"), get("hour") % 24, get("minute")) - t;
  };
  const first = guess - offsetAt(guess);
  return new Date(guess - offsetAt(first));
}

function zonedParts(d: Date, timeZone: string) {
  const parts = new Intl.DateTimeFormat("en-US", {
    timeZone, hourCycle: "h23", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", weekday: "short",
  }).formatToParts(d);
  const get = (k: string) => parts.find((p) => p.type === k)!.value;
  return { year: Number(get("year")), month: Number(get("month")), day: Number(get("day")), hour: Number(get("hour")), weekday: get("weekday") };
}

export interface ScheduleSuggestion {
  key: "tomorrowMorning" | "thisAfternoon" | "mondayMorning";
  at: Date;
}

/** Gmail's suggestions (PROMPT 6.4): tomorrow 8:00, this afternoon 13:00 (if still ahead), next Monday 8:00 — in the user's zone. */
export function scheduleSuggestions(now: Date, timeZone: string): ScheduleSuggestion[] {
  const p = zonedParts(now, timeZone);
  const day = (offset: number) => {
    const d = new Date(Date.UTC(p.year, p.month - 1, p.day + offset));
    return { y: d.getUTCFullYear(), m: d.getUTCMonth() + 1, d: d.getUTCDate() };
  };
  const out: ScheduleSuggestion[] = [];
  if (p.hour < 12) {
    const t = day(0);
    out.push({ key: "thisAfternoon", at: zonedToUtc(t.y, t.m, t.d, 13, 0, timeZone) });
  }
  const tm = day(1);
  out.push({ key: "tomorrowMorning", at: zonedToUtc(tm.y, tm.m, tm.d, 8, 0, timeZone) });
  const weekdays = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
  const toMonday = ((8 - weekdays.indexOf(p.weekday)) % 7) || 7;
  const mo = day(toMonday);
  if (toMonday > 1) out.push({ key: "mondayMorning", at: zonedToUtc(mo.y, mo.m, mo.d, 8, 0, timeZone) }); // else it is tomorrow
  return out;
}

/** The editor remembers an upload by its bare id and a picture of the quoted message by its whole reference. */
const withKind = (picture: string) => (picture.includes("@") ? picture : `${picture}@upload`);

/** Inline images: the editor shows blob: URLs; the stored HTML references uploads as cid:{id}@upload. */
export function toStoredHtml(html: string): string {
  const doc = new DOMParser().parseFromString(html, "text/html");
  doc.querySelectorAll("img[data-upload]").forEach((img) => {
    img.setAttribute("src", `cid:${withKind(img.getAttribute("data-upload")!)}`);
  });
  return doc.body.innerHTML;
}

const upload = /^([0-9a-f]{32})@upload$/i;
const quoted = /^([0-9a-f]{32})\.([0-9.]{1,100})@part$/i;

/** The pictures a stored text shows: ids of uploads, and pictures of a quoted message as "message.part@part" (BUG-668). */
export function picturesIn(html: string): string[] {
  const ids = [...html.matchAll(/cid:([0-9a-f]{32}(?:\.[0-9.]{1,100}@part|@upload))/gi)].map((m) => m[1]!.toLowerCase().replace(/@upload$/, ""));
  return [...new Set(ids)];
}

/** Message and part of a quoted picture, or null for an upload. */
export function quotedPicture(picture: string): { messageId: string; part: string } | null {
  const m = quoted.exec(picture);
  return m ? { messageId: asGuid(m[1]!), part: m[2]! } : null;
}

/** What the recipient gets as a file: a picture of the text only in plain text, where the text cannot show it (BUG-667). */
export function sentAsFiles(s: Pick<DraftState, "attachments" | "html" | "plainText">): DraftAttachment[] {
  const shown = (a: DraftAttachment) => {
    const id = (a.uploadId ?? a.messageId ?? "").replace(/-/g, "").toLowerCase();
    return s.html.toLowerCase().includes(a.kind === "part" ? `${id}.${a.partPath}@part` : id);
  };
  return s.attachments.filter((a) => !a.inline || (s.plainText && shown(a)));
}

export function toEditorHtml(html: string, urlFor: (picture: string) => string | undefined): string {
  const doc = new DOMParser().parseFromString(html, "text/html");
  doc.querySelectorAll("img").forEach((img) => {
    const ref = /^cid:(.+)$/i.exec(img.getAttribute("src") ?? "")?.[1]?.toLowerCase() ?? "";
    const picture = upload.exec(ref)?.[1] ?? (quoted.test(ref) ? ref : null);
    if (!picture) return;
    img.setAttribute("data-upload", picture);
    const url = urlFor(picture);
    if (url) img.setAttribute("src", url);
  });
  return doc.body.innerHTML;
}

/**
 * An upload id as the API's JSON expects a Guid (8-4-4-4-12). The tus URL carries it without hyphens, and so do the
 * cid: references in the stored HTML; System.Text.Json refuses that form (BUG-083).
 */
export function asGuid(id: string): string {
  const hex = id.replace(/-/g, "").toLowerCase();
  return /^[0-9a-f]{32}$/.test(hex) ? `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}` : id;
}

/**
 * Outlook "@mention": the name being typed after "@" just before the cursor (at the start or after a space or bracket),
 * or null. An e-mail address being typed ("an@doitac") is not a mention.
 */
export function mentionQuery(textBefore: string): string | null {
  const m = /(?:^|[\s([{"'])@([\p{L}\p{N}._-]{1,40})$/u.exec(textBefore);
  return m ? m[1]! : null;
}

/** Where a link typed by hand leads: surrounding spaces do not count, an e-mail address opens a new message (BUG-666). */
export function linkHref(typed: string): string | null {
  const s = typed.trim();
  if (!s) return null;
  if (/^(https?:|mailto:|tel:)/i.test(s)) return s;
  return isValidAddress(s) ? `mailto:${s}` : `https://${s}`;
}

/** Recipients after a mention: the person joins To unless already in To, Cc or Bcc. */
export function addMentioned(to: Recipient[], others: Recipient[], person: Recipient): Recipient[] {
  const a = person.address.toLowerCase();
  return [...to, ...others].some((r) => r.address.toLowerCase() === a) ? to : [...to, person];
}

/** A suggestion still fits the text being typed (its address or name contains it, accents aside as on the server). */
export function stillMatches(o: { address: string; name: string | null }, q: string): boolean {
  const needle = fold(q.trim());
  return needle.length > 0 && (fold(o.address).includes(needle) || fold(o.name ?? "").includes(needle));
}

/** What a mailto: URI asks for (RFC 6068): recipients of each field, subject and plain-text body. */
export interface MailtoRequest {
  to: Recipient[];
  cc: Recipient[];
  bcc: Recipient[];
  subject: string;
  body: string;
}

/**
 * Reads a mailto: URI (RFC 6068 2): the addresses before "?" and every to/cc/bcc field (comma-separated, percent-encoded,
 * all kept), subject and body. Other header fields are ignored, as section 3 allows (a link may not set, e.g., From).
 * Null when it is not a mailto: URI or names nobody and nothing.
 */
export function parseMailto(uri: string): MailtoRequest | null {
  if (!/^mailto:/i.test(uri)) return null;
  const rest = uri.slice(7);
  const q = rest.indexOf("?");
  const decode = (s: string) => {
    try {
      return decodeURIComponent(s);
    } catch {
      return s;
    }
  };
  const req: MailtoRequest = { to: [], cc: [], bcc: [], subject: "", body: "" };
  const add = (list: Recipient[], value: string) => {
    for (const r of parseRecipients(decode(value)).valid) {
      if (!list.some((x) => x.address.toLowerCase() === r.address.toLowerCase())) list.push(r);
    }
  };
  add(req.to, q < 0 ? rest : rest.slice(0, q));
  if (q >= 0) {
    for (const pair of rest.slice(q + 1).split("&")) {
      const eq = pair.indexOf("=");
      if (eq <= 0) continue;
      const name = decode(pair.slice(0, eq)).toLowerCase();
      const value = pair.slice(eq + 1);
      if (name === "to" || name === "cc" || name === "bcc") add(req[name], value);
      else if (name === "subject" && !req.subject) req.subject = decode(value);
      else if (name === "body" && !req.body) req.body = decode(value).replace(/\r\n/g, "\n");
    }
  }
  return req.to.length + req.cc.length + req.bcc.length > 0 || req.subject || req.body ? req : null;
}

/** Plain text as editor paragraphs (one per line, characters escaped). */
export function textToHtml(text: string): string {
  const esc = (s: string) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
  return text ? text.split("\n").map((l) => `<p>${esc(l)}</p>`).join("") : "";
}

/** Where a mailto: link in a message opens: this app, which then opens a compose window (the frame cannot run scripts). */
export function mailtoAppUrl(origin: string, uri: string): string {
  return `${origin}/mail/inbox?mailto=${encodeURIComponent(uri)}`;
}
