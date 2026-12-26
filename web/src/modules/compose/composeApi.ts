import { api, apiFor } from "../../api/client";
import { offlineMail } from "../../offline/instance";
import { quotedPicture, type Recipient } from "./compose";

export interface DraftAttachment {
  kind: "upload" | "part" | "message";
  uploadId: string | null;
  messageId: string | null;
  partPath: string | null;
  fileName: string;
  contentType: string;
  size: number;
  inline: boolean;
}

export interface DraftState {
  from: string | null;
  to: Recipient[];
  cc: Recipient[];
  bcc: Recipient[];
  subject: string;
  html: string;
  inReplyTo: string | null;
  references: string[];
  replyToMessageId: string | null;
  mode: "new" | "reply" | "replyAll" | "forward";
  /** BlueDrive files shared as links (docs/16 D3): recipients get access on send. */
  driveLinks?: { id: string; name: string; webUrl: string; role: "view" | "edit" }[];
  attachments: DraftAttachment[];
  /** Confidential mode (Phase 12): outside recipients get a link that expires; optional mailed code. */
  confidential?: { expiresDays: number; requireCode: boolean } | null;
  /** Outlook "Importance". */
  importance?: "high" | "normal" | "low";
  /** Outlook "Request a read receipt" (Disposition-Notification-To, RFC 8098). */
  readReceipt?: boolean;
  /** Outlook "Request a delivery receipt" (DSN, RFC 3461/3464). */
  deliveryReceipt?: boolean;
  /** Outlook "Direct replies to": Reply-To addresses. */
  replyTo?: Recipient[];
  /** Outlook "Use voting buttons": 2 to 6 choices, or null. */
  votingOptions?: string[] | null;
  /** Outlook "Sensitivity" (Sensitivity header). */
  sensitivity?: Sensitivity;
  /** Outlook "Expires after": ISO time, or null. */
  expiresAt?: string | null;
  /** Outlook "Flag for Recipients": flag text and due time (X-Message-Flag, Reply-By). */
  recipientFlag?: string | null;
  recipientFlagDue?: string | null;
  /** Outlook "Plain Text": sent without HTML. */
  plainText?: boolean;
  /** Outlook "Save Sent Item To": a label the Sent copy also gets. */
  saveSentLabelId?: string | null;
  /** Outlook "Sign" / "Encrypt" (S/MIME); null = the person's "always" settings. */
  smimeSign?: boolean | null;
  smimeEncrypt?: boolean | null;
}

export const sensitivities = ["normal", "personal", "private", "confidential"] as const;
export type Sensitivity = (typeof sensitivities)[number];

export interface DraftDto {
  id: string;
  version: number;
  state: DraftState;
  messageId: string | null;
  updatedAt: string;
  /** Why its last send failed for good, in the user's language (BUG-112). */
  sendError?: string | null;
}

export interface FromOption {
  address: string;
  name: string;
  kind: "primary" | "alias" | "shared" | "onBehalf";
}

export interface Suggestion {
  name: string | null;
  address: string;
  kind: "user" | "group" | "shared" | "orgContact" | "contact" | "recent";
}

export interface SendResult {
  outgoingId: string;
  draftId: string;
  sendAt: string;
  scheduled: boolean;
  /** BlueDrive's answer for each recipient of each linked file. */
  driveShares?: { fileId: string; fileName: string; email: string; outcome: "granted" | "link_only" | "refused"; reason?: string | null }[];
}

export interface Signature {
  id: string;
  name: string;
  html: string;
  isDefaultNew: boolean;
  isDefaultReply: boolean;
  fromAddress: string | null;
}

export interface Template {
  id: string;
  name: string;
  subject: string;
  html: string;
}

export interface PendingSend {
  id: string;
  draftId: string;
  status: "UNDO_WINDOW" | "SCHEDULED" | "SUBMITTING";
  sendAt: string;
}

export const emptyDraft = (): DraftState => ({
  from: null, to: [], cc: [], bcc: [], subject: "", html: "", inReplyTo: null, references: [], replyToMessageId: null, mode: "new", attachments: [],
});

/** Outlook link preview: what the server read of a public page (null when it has nothing to show). */
export interface LinkPreview {
  url: string;
  title: string;
  description: string | null;
  site: string;
}

/** A draft first saved offline (D32) goes on as the server's once it was sent there. */
async function onServer(draftId: string | null, version: number | null): Promise<{ id: string | null; version: number | null }> {
  const own = { id: draftId, version };
  return draftId?.startsWith("offline-") ? ((await offlineMail.serverDraft(draftId)) ?? own) : own;
}

/** What a message being written needs of its mailbox. */
const ofMailbox = (a: Pick<typeof api, "get" | "post" | "delete" | "blob">) => ({
  fromOptions: () => a.get<FromOption[]>("/api/v1/mail/compose/from-options"),
  fromMessage: (messageId: string, mode: "reply" | "replyAll" | "forward" | "forwardAttachment" | "resend") =>
    a.get<DraftState>(`/api/v1/mail/compose/from-message/${messageId}?mode=${mode}`),
  save: async (draftId: string | null, version: number | null, state: DraftState) => {
    const d = await onServer(draftId, version);
    return a.post<DraftDto>("/api/v1/mail/drafts", { draftId: d.id, version: d.version, state });
  },
  get: (draftId: string) => a.get<DraftDto>(`/api/v1/mail/drafts/${draftId}`),
  discard: async (draftId: string) => a.delete<boolean>(`/api/v1/mail/drafts/${(await onServer(draftId, null)).id ?? draftId}`),
  send: async (draftId: string, body: { scheduleAt?: string; archive?: boolean; undoSeconds: number }) =>
    a.post<SendResult>(`/api/v1/mail/drafts/${(await onServer(draftId, null)).id ?? draftId}/send`, body),
  cancel: (outgoingId: string) => a.post<string>(`/api/v1/mail/outgoing/${outgoingId}/cancel`, {}),
  /** A picture of the text: an upload, or one of the message quoted. */
  picture: (picture: string) => {
    const q = quotedPicture(picture);
    return a.blob(q ? `/api/v1/mail/messages/${q.messageId}/picture?part=${q.part}` : `/api/v1/uploads/${picture}/content`);
  },
});

export const composeApi = {
  ...ofMailbox(api),
  /** The same for a window's own mailbox. */
  in: (mailbox: string | null) => ofMailbox(apiFor(mailbox)),
  linkPreview: (url: string) => api.get<LinkPreview | null>(`/api/v1/mail/link-preview?url=${encodeURIComponent(url)}`),
  suggest: (q: string) => api.get<Suggestion[]>(`/api/v1/mail/compose/suggest?q=${encodeURIComponent(q)}`),
  byMessage: (messageId: string) => api.get<DraftDto>(`/api/v1/mail/drafts/by-message/${messageId}`),
  pending: () => api.get<PendingSend[]>("/api/v1/mail/outgoing"),
  signatures: () => api.get<Signature[]>("/api/v1/mail/signatures"),
  saveSignature: (s: Omit<Signature, "id"> & { id: string | null }) => api.post<string>("/api/v1/mail/signatures", s),
  deleteSignature: (id: string) => api.delete<boolean>(`/api/v1/mail/signatures/${id}`),
  templates: () => api.get<Template[]>("/api/v1/mail/templates"),
  saveTemplate: (t: Omit<Template, "id"> & { id: string | null }) => api.post<string>("/api/v1/mail/templates", t),
  deleteTemplate: (id: string) => api.delete<boolean>(`/api/v1/mail/templates/${id}`),
};
