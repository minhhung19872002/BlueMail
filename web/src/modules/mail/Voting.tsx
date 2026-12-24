import { useState } from "react";
import { Alert, App, Button, Input, Modal, Space, Table, Typography } from "antd";
import { useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import type { ThreadMessage } from "../../api/types";
import { useMe } from "../../session";
import { useMailbox } from "../../store/mailbox";
import { useOnce } from "../../useOnce";
import { composeApi } from "../compose/composeApi";
import { mailKeys } from "./mailApi";
import { authWarnings, domainOf, isExternal } from "./mailView";
import { holds, useMyAddresses } from "./useMyAddresses";

// Outlook "Use voting buttons": the sender offers choices, a vote is a reply whose subject starts with "Choice:".

export const votingPresets = ["approveReject", "yesNo", "yesNoMaybe"] as const;
export type VotingPreset = (typeof votingPresets)[number];

/** The choices as the client normalises them (the server applies the same rules). */
export function normalizeOptions(options: string[]): string[] | null {
  const seen = new Set<string>();
  const out: string[] = [];
  for (const raw of options) {
    const o = raw.replace(/[;:]/g, "").trim().slice(0, 40).trim();
    if (!o || seen.has(o.toLowerCase())) continue;
    seen.add(o.toLowerCase());
    out.push(o);
    if (out.length === 6) break;
  }
  return out.length >= 2 ? out : null;
}

/** "Approve: Budget" (the original subject without its reply prefixes). */
export function voteSubject(option: string, subject: string | null): string {
  const base = (subject ?? "").replace(/^\s*((re|fw|fwd|tr|aw|sv|vs)\s*:\s*)+/i, "").trim();
  return `${option}: ${base}`;
}

/** The choice a reply's subject carries, if any. */
export function voteOf(subject: string | null, options: string[]): string | null {
  const s = (subject ?? "").trim().toLowerCase();
  return options.find((o) => s.startsWith(o.toLowerCase() + ":")) ?? null;
}

export interface Tally {
  option: string;
  voters: string[];
}

/**
 * Outlook's "Tracking": who answered what, from the replies in the conversation after the request. A reply whose From is not
 * the sender's own does not vote in that name: DMARC failed, or one of our addresses came from outside unproven (BUG-200).
 */
export function tally(request: ThreadMessage, messages: ThreadMessage[], ours: string[] = []): Tally[] {
  const asked = request.message.from?.address.toLowerCase();
  const options = request.message.votingOptions ?? [];
  const latest = new Map<string, string>();
  const after = messages.filter((m) => m.message.receivedAt >= request.message.receivedAt && m.message.id !== request.message.id);
  for (const m of after) {
    const from = m.message.from?.address.toLowerCase();
    if (!from || from === asked || !fromIsSender(from, m.message.authResults, ours)) continue;
    const v = voteOf(m.message.subject, options);
    if (v) latest.set(from, v); // a later vote replaces an earlier one, as Outlook
  }
  return options.map((option) => ({ option, voters: [...latest.entries()].filter(([, v]) => v === option).map(([a]) => a).sort() }));
}

function fromIsSender(from: string, authResults: string | null, ours: string[]): boolean {
  if (authWarnings(authResults).includes("dmarc")) return false;
  const domain = domainOf(from);
  const mine = ours.some((o) => domain === o.toLowerCase() || domain.endsWith("." + o.toLowerCase()));
  return !mine || !isExternal(from, ours, authResults);
}

/** My own vote in the conversation, if I answered already, from any of my addresses. */
export function myVote(request: ThreadMessage, messages: ThreadMessage[], mine: string[]): string | null {
  const options = request.message.votingOptions ?? [];
  let vote: string | null = null;
  for (const m of messages) {
    if (m.message.id === request.message.id || m.message.receivedAt < request.message.receivedAt) continue;
    if (!holds(mine, m.message.from?.address)) continue;
    vote = voteOf(m.message.subject, options) ?? vote;
  }
  return vote;
}

/**
 * Outlook voting above the conversation: the sender sees the tally, a recipient the buttons. "Mine" is what belongs to the open
 * mailbox: by the person's main address alone, a vote from an alias or a shared mailbox was asked for again, and a request sent
 * from there showed buttons to its own sender (BUG-679).
 */
export function Voting({ request, messages }: { request: ThreadMessage; messages: ThreadMessage[] }) {
  const me = useMe();
  const mailboxId = useMailbox((s) => s.mailboxId);
  const my = useMyAddresses();
  if (!my.ready) return null; // not the wrong one of the two for a moment
  return holds(my.mailbox, request.message.from?.address)
    ? <VoteTally request={request} messages={messages} ours={me.domains} />
    // Without "send as" a vote from a shared mailbox goes out in the person's own name.
    : <VoteBar request={request} messages={messages} mine={my.mine} mailboxId={mailboxId} />;
}

/** Recipient side: the buttons, or the vote already sent. */
function VoteBar({ request, messages, mine, mailboxId }: { request: ThreadMessage; messages: ThreadMessage[]; mine: string[]; mailboxId: string | null }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const [choice, setChoice] = useState<string | null>(null);
  const [busy, once] = useOnce();
  const options = request.message.votingOptions ?? [];
  const voted = myVote(request, messages, mine);

  const vote = async (option: string) => {
    setChoice(option);
    // One mailbox for the whole vote, also when another one is opened meanwhile.
    const mailbox = composeApi.in(mailboxId);
    let draftId: string | null = null;
    try {
      // A reply to the sender only, sent at once (Outlook "Send the response now").
      const initial = await mailbox.fromMessage(request.message.id, "reply");
      const draft = await mailbox.save(null, null, { ...initial, subject: voteSubject(option, request.message.subject), html: `<p>${escapeHtml(option)}</p>`, votingOptions: null });
      draftId = draft.id;
      await mailbox.send(draft.id, { undoSeconds: 5 });
      message.success(t("vote.sent", { option }));
      void qc.invalidateQueries({ queryKey: ["thread"] });
      void qc.invalidateQueries({ queryKey: mailKeys.lists });
    } catch {
      message.error(t("errors.actionFailed"));
      // A vote that did not go out stayed in Drafts. The server keeps a draft that is being sent after all.
      if (draftId) await mailbox.discard(draftId).catch(() => undefined);
    }
  };

  return (
    <Alert className="bm-vote" type="info" showIcon
      message={voted ? t("vote.youVoted", { option: voted }) : t("vote.ask")}
      description={
        <Space wrap>
          {options.map((o) => (
            <Button key={o} size="small" type={voted === o ? "primary" : "default"} loading={busy && choice === o} disabled={busy}
              onClick={() => void once(() => vote(o))}>{o}</Button>
          ))}
        </Space>
      } />
  );
}

/** Sender side: the tally of answers in the conversation. */
function VoteTally({ request, messages, ours }: { request: ThreadMessage; messages: ThreadMessage[]; ours: string[] }) {
  const { t } = useTranslation();
  const rows = tally(request, messages, ours);
  const total = rows.reduce((n, r) => n + r.voters.length, 0);
  return (
    <div className="bm-vote" role="region" aria-label={t("vote.tracking")}>
      <Typography.Text strong>{t("vote.tracking")}</Typography.Text>{" "}
      <Typography.Text type="secondary">{t("vote.responses", { count: total })}</Typography.Text>
      <Table size="small" pagination={false} rowKey="option" dataSource={rows} columns={[
        { title: t("vote.choice"), dataIndex: "option", width: "30%" },
        { title: t("vote.count"), render: (_, r) => r.voters.length, width: "15%" },
        { title: t("vote.who"), render: (_, r) => <span className="bm-vote-who">{r.voters.join(", ")}</span> },
      ]} />
    </div>
  );
}

/** Compose: choose a preset or type custom choices. */
export function CustomChoices({ open, initial, onClose, onSave }: { open: boolean; initial: string[]; onClose: () => void; onSave: (options: string[]) => void }) {
  const { t } = useTranslation();
  const [text, setText] = useState(initial.join("; "));
  const options = normalizeOptions(text.split(";"));
  return (
    <Modal open={open} title={t("vote.custom")} onCancel={onClose} okButtonProps={{ disabled: !options }} destroyOnHidden
      onOk={() => options && onSave(options)} afterOpenChange={(o) => { if (o) setText(initial.join("; ")); }}>
      <Input value={text} onChange={(e) => setText(e.target.value)} aria-label={t("vote.custom")} placeholder={t("vote.customPlaceholder")} />
      <Typography.Text type="secondary">{t("vote.customHint")}</Typography.Text>
    </Modal>
  );
}

function escapeHtml(s: string): string {
  return s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
}
