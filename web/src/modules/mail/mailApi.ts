import { api, apiFor } from "../../api/client";
import type { ListSort } from "../../api/types";
import type { ConversationPage, ConversationSummary, Labels, MailChanges, MessageBody, Original, Thread } from "../../api/types";

// Calls of the mail reading API (docs/05-api.md). Query keys live here so invalidation stays consistent.

export const mailKeys = {
  labels: ["labels"] as const,
  lists: ["conversations"] as const,
  list: (scope: string, cursor: string | null) => ["conversations", scope, cursor] as const,
  thread: (id: string) => ["thread", id] as const,
  body: (id: string, images: boolean, html = false) => ["body", id, images, html] as const,
};

export interface ListScope {
  labelId: string | null; // null = All Mail
  q?: string; // Gmail-style search query (PROMPT 6.7)
  /** Outlook "Sort by"; date (newest first) when absent. */
  sort?: ListSort;
  asc?: boolean;
}

export function scopeKey(s: ListScope): string {
  return (s.labelId ?? "all") + (s.q ? "?" + s.q : "") + (s.sort && s.sort !== "date" ? `#${s.sort}${s.asc ? "+" : "-"}` : "");
}

export function listConversations(scope: ListScope, cursor: string | null, limit = 50, threads = true, of: Pick<typeof api, "get"> = api): Promise<ConversationPage> {
  const q = new URLSearchParams({ limit: String(limit) });
  if (!threads) q.set("threads", "false");
  if (scope.labelId) q.set("labelId", scope.labelId);
  else q.set("view", "all");
  if (scope.q) q.set("q", scope.q);
  if (scope.sort && scope.sort !== "date") {
    q.set("sort", scope.sort);
    if (scope.asc) q.set("asc", "true");
  }
  if (cursor) q.set("cursor", cursor);
  return of.get<ConversationPage>(`/api/v1/mail/conversations?${q.toString()}`);
}

export interface Snoozed {
  threadId: string;
  untilAt: string;
}

export const getSnoozed = () => api.get<Snoozed[]>("/api/v1/mail/snoozed");

export interface UnsubscribeResult {
  outcome: "DONE" | "OPEN_URL";
  url: string | null;
}

export const unsubscribe = (messageId: string) => api.post<UnsubscribeResult>(`/api/v1/mail/messages/${messageId}/unsubscribe`, {});

export interface ReadReceiptResult {
  outcome: "SENT" | "DECLINED" | "ALREADY";
}

/** Send (or decline) the read receipt a message asks for. */
export const answerReadReceipt = (messageId: string, send: boolean, automatic = false) =>
  api.post<ReadReceiptResult>(`/api/v1/mail/messages/${messageId}/read-receipt`, { send, automatic });

export const getThread = (id: string, of: Pick<typeof api, "get"> = api) => of.get<Thread>(`/api/v1/mail/threads/${id}`);

export const getBody = (id: string, showImages: boolean, showHtml = false) =>
  api.get<MessageBody>(`/api/v1/mail/messages/${id}/body?showImages=${showImages ? "true" : "false"}${showHtml ? "&showHtml=true" : ""}`);

export const getOriginal = (id: string) => api.get<Original>(`/api/v1/mail/messages/${id}/original`);

/** Where BlueOffice shows an Office attachment and the token to post to it (docs/16). */
export interface OfficeView { actionUrl: string; accessToken: string; accessTokenTtl: number }

export interface SavedToDrive { folderUrl: string; files: { part: string; fileId: string; name: string }[] }
/** Save attachments to the person's BlueDrive (docs/16 D1); the server exchanges the person's token at BlueID. */
export const saveToDrive = (messageId: string, parts: string[]) => api.post<SavedToDrive>(`/api/v1/mail/messages/${messageId}/save-to-drive`, { parts });
export const officeView = (messageId: string, part: string) => api.post<OfficeView>(`/api/v1/mail/messages/${messageId}/office-view`, { part });

export const trustImages = (id: string) => api.post<boolean>(`/api/v1/mail/messages/${id}/trust-images`, {});

export const getChanges = (since: number, mailbox: string | null) => apiFor(mailbox).get<MailChanges>(`/api/v1/mail/changes?sinceModseq=${since}`);

export type MailAction =
  | "markRead" | "markUnread" | "star" | "unstar" | "important" | "notImportant" | "archive" | "moveToInbox"
  | "trash" | "untrash" | "spam" | "notSpam" | "addLabel" | "removeLabel" | "moveTo" | "deleteForever" | "mute" | "unmute" | "reportPhishing" | "snooze" | "unsnooze" | "pin" | "unpin";

/** What an action is about: whole conversations, or single messages (conversation view off). */
export interface Rows {
  threadIds?: string[];
  messageIds?: string[];
  /** Dragged out of Trash or Spam: only what is there moves, and out of it. */
  fromLabelId?: string;
}

/** The id of a list row; {@link rowsOf} says what kind it is. */
export const rowId = (c: Pick<ConversationSummary, "threadId" | "messageId">): string => c.messageId ?? c.threadId;
export const rowsOf = (ids: string[], single: boolean): Rows => (single ? { messageIds: ids } : { threadIds: ids });

export interface ActionRequest {
  action: MailAction;
  threadIds?: string[];
  messageIds?: string[];
  labelId?: string;
  fromLabelId?: string;
  snoozeUntil?: string;
}

/** Server limit per request; "select all" beyond it runs as a background bulk job (PROMPT 8.3). */
export const maxSelection = 500;

/** Most conversations one bulk job changes (BulkMailJobWorker.MaxThreads). */
export const maxBulk = 50_000;

export interface BulkJob {
  id: string;
  status: "QUEUED" | "RUNNING" | "DONE" | "FAILED";
  total: number;
  done: number;
  error: string | null;
}

export const startBulkJob = (r: { action: MailAction; labelId?: string; fromLabelId?: string; snoozeUntil?: string; scopeLabelId: string | null; query?: string;
  /** Only the messages that match, not the rest of their conversations. */
  messagesOnly?: boolean }) =>
  api.post<BulkJob>("/api/v1/mail/bulk-jobs", r);

/** Outlook "Empty Trash when signing out": of the person's own mailbox, also when a shared one is open (BUG-540: that one was emptied). */
export async function emptyOwnTrash(): Promise<void> {
  const own = apiFor(null);
  const trash = (await own.get<Labels>("/api/v1/mail/labels")).labels.find((l) => l.systemKey === "TRASH");
  if (trash && trash.total > 0) await own.post<BulkJob>("/api/v1/mail/bulk-jobs", { action: "deleteForever", scopeLabelId: trash.id });
}

export const getBulkJob = (id: string) => api.get<BulkJob>(`/api/v1/mail/bulk-jobs/${id}`);

export const act = (r: ActionRequest) => api.post<{ messages: number; modseq: number }>("/api/v1/mail/actions", r);

export const createLabel = (name: string, colorBg: string | null, parentId: string | null) =>
  api.post<string>("/api/v1/mail/labels", { name, colorBg, colorText: colorBg ? "#ffffff" : null, parentId });

export const deleteLabel = (id: string) => api.delete<boolean>(`/api/v1/mail/labels/${id}`);

export type RecallOutcome = "RECALLED" | "PARTLY" | "READ" | "EXTERNAL" | "GONE" | "FAILED";

export interface RecallResult {
  recipients: { address: string; outcome: RecallOutcome }[];
}

/** Outlook "Recall This Message": unread copies in the organisation are removed. */
export const recallMessage = (messageId: string) => api.post<RecallResult>(`/api/v1/mail/messages/${messageId}/recall`, {});
