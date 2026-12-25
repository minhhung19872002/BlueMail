// DTOs of the BlueMail API (/api/v1). Enum values are UPPER_SNAKE strings.

export interface Me {
  id: string;
  email: string;
  displayName: string;
  tenantId: string;
  tenantName: string;
  locale: string;
  timeZone: string;
  hourCycle: "h12" | "h23" | null;
  weekStart: number | null;
  isPlatformAdmin: boolean;
  isTenantAdmin: boolean;
  permissions: string[];
  branding: string;
  domains: string[];
  /** Policy external_sender_banner (PROMPT 7.4). */
  externalSenderBanner: boolean;
  /** "Save to BlueDrive" is available (BM_DRIVE_API_URL, docs/16 D1). */
  driveSave?: boolean;
  /** BlueDrive's web: its picker for "Attach from BlueDrive" (docs/16 D2). */
  driveWebUrl?: string | null;
  /** Help › Send feedback is on (policy user_feedback, docs/00 D47). */
  feedback?: boolean;
  /** BlueAdmin is set up: the organisation's custom app tiles (P-MAIL-18) and messages (P-MAIL-25) may show. */
  launcherTiles?: boolean;
  /** Set when a platform administrator is signed in as this user for support (PROMPT 7.6). */
}

export type LabelVisibility = "SHOW" | "HIDE" | "IF_UNREAD";

export interface LabelSummary {
  id: string;
  systemKey: string | null;
  name: string;
  parentId: string | null;
  colorBg: string | null;
  colorText: string | null;
  showInList: LabelVisibility;
  showInMessageList: boolean;
  total: number;
  unread: number;
}

export interface Labels {
  mailboxId: string;
  usedBytes: number;
  quotaBytes: number;
  labels: LabelSummary[];
}

export interface Paged<T> {
  items: T[];
  total: number;
  page: number;
  pageSize: number;
}

export type UserStatus = "ACTIVE" | "SUSPENDED" | "DELETED";

export interface AdminUser {
  id: string;
  email: string;
  displayName: string;
  status: UserStatus;
  isTenantAdmin: boolean;
  quotaBytes: number;
  lastLoginAt: string | null;
  createdAt: string;
}

export interface Tenant {
  id: string;
  code: string;
  name: string;
  kind: "CUSTOMER" | "PLATFORM";
  status: "ACTIVE" | "SUSPENDED" | "TRIAL";
  plan: string;
  userLimit: number;
  storageQuotaBytes: number;
  defaultLocale: string;
  defaultTimeZone: string;
  users: number;
  domains: string[];
}

export interface SessionInfo {
  id: string;
  device: string | null;
  ip: string | null;
  userAgent: string | null;
  createdAt: string;
  lastSeenAt: string;
  isCurrent: boolean;
}

export const Permission = {
  PlatformTenantsView: "mail.platform.tenants.view",
  PlatformTenantsEdit: "mail.platform.tenants.edit",
  AdminUsersView: "mail.admin.users.view",
  AdminUsersEdit: "mail.admin.users.edit",
} as const;

// ---- mail reading (Phase 4) ----

export interface Participant {
  name: string | null;
  address: string;
  unread: boolean;
}

export interface ConversationSummary {
  threadId: string;
  /** Set when the list shows single messages (conversation view off): the row is this message, not its conversation. */
  messageId?: string | null;
  latestMessageId: string;
  lastMessageAt: string;
  subject: string | null;
  snippet: string | null;
  participants: Participant[];
  messageCount: number;
  unreadCount: number;
  starred: boolean;
  important: boolean;
  hasAttachments: boolean;
  attachmentNames: string[];
  labelIds: string[];
  muted: boolean;
  /** Sender's importance (Outlook "!"): 1 high, 3 normal, 5 low. */
  priority: number;
  /** Outlook "Pin": shown at the top of its folder. */
  pinned: boolean;
}

export interface ConversationPage {
  items: ConversationSummary[];
  nextCursor: string | null;
  total: number;
  /** False for very large lists: total is then a lower bound ("1–50 of many"). */
  totalExact: boolean;
  /** The order applied: very large lists stay by date even when another order was asked for. */
  sort: ListSort;
}

export type ListSort = "date" | "from" | "subject" | "size";

export interface Address {
  name: string | null;
  address: string;
}

export type VirusStatus = "CLEAN" | "INFECTED" | "SUSPICIOUS" | "UNSCANNED";

export interface Attachment {
  id: string;
  partPath: string;
  fileName: string | null;
  contentType: string;
  size: number;
  inline: boolean;
  virusStatus: VirusStatus;
  downloadUrl: string | null;
  viewUrl: string | null;
  /** BlueOffice can show it (read-only WOPI, docs/16). */
  officeView?: boolean;
}

export interface MessageView {
  id: string;
  threadId: string;
  rfcMessageId: string | null;
  subject: string | null;
  from: Address | null;
  to: Address[];
  cc: Address[];
  replyTo: Address[];
  sentAt: string | null;
  receivedAt: string;
  size: number;
  snippet: string | null;
  seen: boolean;
  starred: boolean;
  important: boolean;
  draft: boolean;
  labelIds: string[];
  authResults: string | null;
  spamReport: string | null;
  spamScore: number | null;
  listUnsubscribe: string | null;
  modseq: number;
  /** Sender's importance: 1 high, 3 normal, 5 low. */
  priority: number;
  /** Where the sender wants a read receipt (RFC 8098); null when not asked. */
  readReceiptTo: string | null;
  /** A receipt was sent or declined already ($MDNSent, also from other mail programs). */
  readReceiptSent: boolean;
  /** Outlook voting buttons the sender offers (X-BlueMail-Voting); null when none. */
  votingOptions: string[] | null;
  /** Outlook "Sensitivity" the sender set (personal, private, confidential); null = normal. */
  sensitivity?: "personal" | "private" | "confidential" | null;
  /** Outlook "Expires after" (Expires header); null when none. */
  expiresAt?: string | null;
}

export interface ThreadMessage {
  message: MessageView;
  attachments: Attachment[];
  rawUrl: string;
}

export interface Thread {
  threadId: string;
  subject: string | null;
  muted: boolean;
  messages: ThreadMessage[];
  pinned: boolean;
}

export interface MessageBody {
  htmlDocument: string | null;
  text: string | null;
  hasRemoteImages: boolean;
  remoteImagesShown: boolean;
  senderTrusted: boolean;
  calendar: string | null;
  zipUrl: string | null;
  /** Outlook "Read all standard mail in plain text": the HTML was not sent; "show as HTML" asks for it. */
  convertedToText?: boolean;
  /** Only the beginning of a very long body is shown; the whole message is in the download. */
  clipped?: boolean;
  /** S/MIME: signature and encryption of the message (null when it has none). */
  smime?: SmimeSummary | null;
  /** For S/MIME mail: the attachments inside the opened message (the stored ones are the S/MIME layer). */
  attachments?: Attachment[] | null;
}

export type SmimeStatus = "Valid" | "Invalid" | "Untrusted" | "Expired" | "Revoked" | "AddressMismatch" | "RevocationUnknown";

export interface SmimeSummary {
  isSigned: boolean;
  isEncrypted: boolean;
  status: SmimeStatus | null;
  detail: string | null;
  signerAddresses: string[];
  signerSubject: string | null;
  signerIssuer: string | null;
  signedAt: string | null;
  certificateNotAfter: string | null;
  error: string | null;
  /** Encrypted in a way that does not show changes: remote images are never loaded. */
  mayBeAltered?: boolean;
}

export interface Original {
  headers: string;
  authResults: string | null;
  size: number;
  rawUrl: string;
}

export interface MailChanges {
  highestModseq: number;
  changed: { id: string; threadId: string; modseq: number; seen: boolean; starred: boolean; labelIds: string[] }[];
  removed: string[];
  tooOld: boolean;
}

export interface AuthResultsSummary {
  spf?: string;
  dkim?: { result: string; domain: string | null; selector: string | null; reason: string }[];
  dmarc?: string;
  dmarcPolicy?: string;
  fromDomain?: string | null;
  arc?: string;
  spfDomain?: string | null;
  /** Received over TLS at our MX (absent on mail stored before this was recorded and on internal mail). */
  tls?: boolean;
}
