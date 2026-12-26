import { useState } from "react";
import { Alert, App, Button, Card, DatePicker, Dropdown, Input, Modal, Radio, Space, Spin, Tooltip, Typography } from "antd";
import { CalendarOutlined, CheckOutlined, ClockCircleOutlined, CloseOutlined, EnvironmentOutlined, QuestionOutlined, SyncOutlined, TeamOutlined } from "@ant-design/icons";
import { type Dayjs } from "dayjs";
import { fromPicker, toPicker } from "../../picker";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { api, ApiError } from "../../api/client";
import { usePickerFormats, useUserFormat } from "../../session";
import type { UserFormat } from "../../format";
import { mailKeys } from "./mailApi";
import { focusField } from "../../dialogFocus";

export type InviteResponse = "ACCEPTED" | "TENTATIVE" | "DECLINED";

export interface InvitePerson {
  name: string | null;
  address: string;
  response: string | null;
}

export interface Invite {
  method: string;
  uid: string;
  sequence: number;
  summary: string | null;
  location: string | null;
  description: string | null;
  start: string | null;
  end: string | null;
  allDay: boolean;
  timeZone: string | null;
  recurring: boolean;
  organizer: InvitePerson | null;
  attendees: InvitePerson[];
  attendeeCount: number;
  cancelled: boolean;
  iAmOrganizer: boolean;
  canRespond: boolean;
  myResponse: InviteResponse | null;
  respondedAt: string | null;
  /** On a COUNTER to my meeting: the guest who proposed the new time (start/end are the proposal). */
  proposedBy: InvitePerson | null;
  /** The meeting already sits at the proposed time. */
  proposalAccepted: boolean;
  /** On a COUNTER for one meeting of a series: when that meeting was (RECURRENCE-ID). */
  occurrence: string | null;
  /** On a COUNTER to my meeting: I declined it (DECLINECOUNTER sent). */
  proposalDeclined: boolean;
  /** The organizer sent a later version, or cancelled it: this one cannot be answered. */
  outdated?: boolean;
}

export const inviteApi = {
  get: (messageId: string) => api.get<Invite | null>(`/api/v1/mail/messages/${messageId}/invite`),
  respond: (messageId: string, response: InviteResponse, sendReply = true, comment: string | null = null) =>
    api.post<Invite>(`/api/v1/mail/messages/${messageId}/invite/respond`, { response, sendReply, comment }),
  /** Outlook "Tentative / Decline and propose new time" (iTIP COUNTER). */
  propose: (messageId: string, response: "TENTATIVE" | "DECLINED", start: string, end: string, occurrenceDate: string | null = null) =>
    api.post<Invite>(`/api/v1/mail/messages/${messageId}/invite/respond`, { response, sendReply: true, proposedStart: start, proposedEnd: end, occurrenceDate }),
  acceptProposal: (messageId: string) => api.post<Invite>(`/api/v1/mail/messages/${messageId}/invite/accept-proposal`, {}),
  declineProposal: (messageId: string, comment: string | null) =>
    api.post<Invite>(`/api/v1/mail/messages/${messageId}/invite/decline-proposal`, { comment }),
};

/**
 * When an event happens, in the reader's time zone: "Thu, 26 Nov 2026, 09:00 – 10:00", the end date only when it
 * differs; all-day events by date (their end is exclusive, RFC 5545 3.6.1).
 */
export function eventWhen(start: string, end: string | null, allDay: boolean, f: UserFormat): string {
  if (allDay) {
    // All-day dates are calendar dates, not instants: format them in UTC so no zone shifts the day.
    const day = (iso: string) => new Intl.DateTimeFormat(f.locale, { timeZone: "UTC", weekday: "short", day: "numeric", month: "short", year: "numeric" }).format(new Date(iso));
    if (!end) return day(start);
    const last = new Date(new Date(end).getTime() - 86_400_000).toISOString();
    return last.slice(0, 10) <= start.slice(0, 10) ? day(start) : `${day(start)} – ${day(last)}`;
  }
  const dayOpts: Intl.DateTimeFormatOptions = { timeZone: f.timeZone, weekday: "short", day: "numeric", month: "short", year: "numeric" };
  const timeOpts: Intl.DateTimeFormatOptions = { timeZone: f.timeZone, timeStyle: "short", hourCycle: f.hourCycle ?? undefined };
  const dayOf = (iso: string) => new Intl.DateTimeFormat("en-CA", { timeZone: f.timeZone }).format(new Date(iso));
  const s = new Date(start);
  const head = `${new Intl.DateTimeFormat(f.locale, dayOpts).format(s)}, ${new Intl.DateTimeFormat(f.locale, timeOpts).format(s)}`;
  if (!end) return head;
  const e = new Date(end);
  const tail = dayOf(start) === dayOf(end)
    ? new Intl.DateTimeFormat(f.locale, timeOpts).format(e)
    : `${new Intl.DateTimeFormat(f.locale, dayOpts).format(e)}, ${new Intl.DateTimeFormat(f.locale, timeOpts).format(e)}`;
  return `${head} – ${tail}`;
}

const icons: Record<InviteResponse, JSX.Element> = { ACCEPTED: <CheckOutlined />, TENTATIVE: <QuestionOutlined />, DECLINED: <CloseOutlined /> };

/** The meeting card above a message that carries an invitation (PROMPT 6.3, iMIP RFC 6047). */
export function InviteCard({ messageId }: { messageId: string }) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const key = ["invite", messageId];
  const invite = useQuery({ queryKey: key, queryFn: () => inviteApi.get(messageId) });
  const [note, setNote] = useState<{ r: InviteResponse; text: string } | null>(null);
  const respond = useMutation({
    // Outlook's three ways to answer: send now, edit the response (a note) before sending, don't send a response.
    mutationFn: (a: { r: InviteResponse; send: boolean; comment?: string | null }) => inviteApi.respond(messageId, a.r, a.send, a.comment ?? null),
    onSuccess: (data, a) => {
      qc.setQueryData(key, data);
      setNote(null); // not before: a note that could not be sent stays to be sent again
      void qc.invalidateQueries({ queryKey: mailKeys.lists });
      void qc.invalidateQueries({ queryKey: ["calendar"] });
      message.success(a.send ? t(`invite.sent.${a.r}`) : t("invite.notSent"));
    },
    onError: (e) => void message.error(e instanceof ApiError ? e.title : t("errors.actionFailed")),
  });
  const accept = useMutation({
    mutationFn: () => inviteApi.acceptProposal(messageId),
    onSuccess: (data) => {
      qc.setQueryData(key, data);
      void qc.invalidateQueries({ queryKey: ["calendar"] });
      message.success(t("invite.proposal.acceptedToast"));
    },
    onError: (e) => void message.error(e instanceof ApiError ? e.title : t("errors.actionFailed")),
  });
  const decline = useMutation({
    mutationFn: (comment: string | null) => inviteApi.declineProposal(messageId, comment),
    onSuccess: (data) => {
      qc.setQueryData(key, data);
      setDeclineNote(null);
      void qc.invalidateQueries({ queryKey: mailKeys.lists });
      message.success(t("invite.proposal.declinedToast"));
    },
    onError: (e) => void message.error(e instanceof ApiError ? e.title : t("errors.actionFailed")),
  });
  const [declineNote, setDeclineNote] = useState<string | null>(null);
  const [proposing, setProposing] = useState(false);

  if (invite.isPending) return <Spin size="small" />;
  // An invitation that could not be loaded looked like mail without one (BUG-623).
  if (invite.isError) {
    return (
      <Alert className="bm-banner" type="warning" showIcon message={t("errors.loadInvite")}
        action={<Button size="small" onClick={() => void invite.refetch()}>{t("common.retry")}</Button>} />
    );
  }
  const inv = invite.data;
  if (!inv) return null;

  const who = (p: InvitePerson) => p.name || p.address;
  const replied = inv.method === "REPLY" ? inv.attendees[0] : undefined;
  return (
    <Card className="bm-invite" size="small" role="group" aria-label={t("invite.label")}>
      <Space direction="vertical" size={4} style={{ inlineSize: "100%" }}>
        <Typography.Text strong className="bm-invite-title"><CalendarOutlined /> {inv.summary ?? t("invite.untitled")}</Typography.Text>
        {inv.start && (
          <Typography.Text>
            {eventWhen(inv.start, inv.end, inv.allDay, fmt)}
            {inv.recurring && <Tooltip title={t("invite.recurring")}> <SyncOutlined aria-label={t("invite.recurring")} /></Tooltip>}
          </Typography.Text>
        )}
        {inv.location && <Typography.Text type="secondary"><EnvironmentOutlined /> {inv.location}</Typography.Text>}
        {inv.organizer && (
          <Typography.Text type="secondary">
            {t("invite.organizer", { name: who(inv.organizer) })}
            {inv.attendeeCount > 0 && <> · <TeamOutlined /> {t("invite.attendees", { count: inv.attendeeCount })}</>}
          </Typography.Text>
        )}
        {inv.cancelled && <Alert type="warning" showIcon message={t("invite.cancelled")} />}
        {inv.outdated && !inv.cancelled && <Alert type="warning" showIcon message={t("invite.outdated")} />}
        {replied && <Alert type="info" showIcon message={t(`invite.replied.${replied.response ?? "OTHER"}`, { name: who(replied) })} />}
        {inv.canRespond && (
          <Space wrap>
            {(["ACCEPTED", "TENTATIVE", "DECLINED"] as const).map((r) => (
              <Dropdown.Button key={r} type={inv.myResponse === r ? "primary" : "default"} disabled={respond.isPending}
                loading={respond.isPending && respond.variables?.r === r} onClick={() => respond.mutate({ r, send: true })}
                buttonsRender={([left, right]) => [left, <span key="more" aria-label={t("invite.howToSend", { answer: t(`invite.answer.${r}`) })}>{right}</span>]}
                menu={{
                  items: [
                    { key: "send", label: t("invite.send.now") },
                    { key: "edit", label: t("invite.send.edit") },
                    { key: "none", label: t("invite.send.none") },
                  ],
                  onClick: ({ key }) => {
                    if (key === "send") respond.mutate({ r, send: true });
                    else if (key === "none") respond.mutate({ r, send: false });
                    else setNote({ r, text: "" });
                  },
                }}>
                {icons[r]} {t(`invite.answer.${r}`)}
              </Dropdown.Button>
            ))}
          </Space>
        )}
        {note && (
          <Modal open title={t("invite.send.editTitle", { answer: t(`invite.answer.${note.r}`) })} okText={t("invite.send.ok")}
            onCancel={() => setNote(null)} onOk={() => { respond.mutate({ r: note.r, send: true, comment: note.text.trim() || null }); }} confirmLoading={respond.isPending} afterOpenChange={focusField}>
            <Input.TextArea rows={4} maxLength={2000} value={note.text} aria-label={t("invite.send.noteLabel")}
              placeholder={t("invite.send.noteLabel")} onChange={(e) => setNote({ ...note, text: e.target.value })} />
          </Modal>
        )}
        {inv.canRespond && inv.start && inv.end && !inv.allDay && (
          <Button type="link" size="small" icon={<ClockCircleOutlined />} onClick={() => setProposing(true)} className="bm-invite-propose">
            {t("invite.proposal.button")}
          </Button>
        )}
        {inv.proposedBy && inv.start && (
          // The organizer's view of a COUNTER: who proposes what, and Outlook's "Accept proposal".
          <Alert type="info" showIcon message={inv.occurrence
            ? t("invite.proposal.receivedOccurrence", { name: who(inv.proposedBy), meeting: eventWhen(inv.occurrence, null, inv.allDay, fmt), when: eventWhen(inv.start, inv.end, inv.allDay, fmt) })
            : t("invite.proposal.received", { name: who(inv.proposedBy), when: eventWhen(inv.start, inv.end, inv.allDay, fmt) })}
            action={inv.proposalAccepted
              ? <Typography.Text type="success">{t("invite.proposal.accepted")}</Typography.Text>
              : inv.proposalDeclined
                ? <Typography.Text type="secondary">{t("invite.proposal.declined")}</Typography.Text>
                : (
                  <Space wrap>
                    <Button size="small" type="primary" loading={accept.isPending} disabled={decline.isPending} onClick={() => accept.mutate()}>
                      {t("invite.proposal.accept")}
                    </Button>
                    <Button size="small" loading={decline.isPending} disabled={accept.isPending} onClick={() => setDeclineNote("")}>
                      {t("invite.proposal.declineProposal")}
                    </Button>
                  </Space>
                )} />
        )}
        {declineNote !== null && (
          <Modal open title={t("invite.proposal.declineTitle")} okText={t("invite.proposal.declineSend")}
            onCancel={() => setDeclineNote(null)} onOk={() => decline.mutate(declineNote.trim() || null)} confirmLoading={decline.isPending} afterOpenChange={focusField}>
            <Input.TextArea rows={4} maxLength={2000} value={declineNote} aria-label={t("invite.send.noteLabel")}
              placeholder={t("invite.send.noteLabel")} onChange={(e) => setDeclineNote(e.target.value)} />
          </Modal>
        )}
        {inv.method === "DECLINECOUNTER" && inv.organizer && (
          <Alert type="warning" showIcon message={t("invite.proposal.declinedByOrganizer", { name: who(inv.organizer) })} />
        )}
        {inv.myResponse && <Typography.Text type="secondary">{t(`invite.yours.${inv.myResponse}`)}</Typography.Text>}
        {proposing && inv.start && inv.end && (
          <ProposeTime messageId={messageId} start={inv.start} end={inv.end} recurring={inv.recurring} onClose={() => setProposing(false)}
            onSent={(data) => {
              qc.setQueryData(key, data);
              setProposing(false);
              void qc.invalidateQueries({ queryKey: mailKeys.lists });
              void qc.invalidateQueries({ queryKey: ["calendar"] }); // it was answered too: tentative or declined
            }} />
        )}
      </Space>
    </Card>
  );
}

/**
 * Outlook "Propose new time": a new start and end, sent with a tentative or a declined answer. For a series it is about one
 * meeting (Outlook opens one occurrence first): the day of that meeting is chosen here.
 */
function ProposeTime({ messageId, start, end, recurring, onClose, onSent }: {
  messageId: string; start: string; end: string; recurring: boolean; onClose: () => void; onSent: (data: Invite) => void;
}) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const fmt = useUserFormat();
  const tz = fmt.timeZone || "UTC";
  const dates = usePickerFormats();
  // Pickers show wall times in the user's zone.
  const [from, setFrom] = useState<Dayjs>(toPicker(start, tz));
  const [to, setTo] = useState<Dayjs>(toPicker(end, tz));
  const [answer, setAnswer] = useState<"TENTATIVE" | "DECLINED">("TENTATIVE");
  const [meeting, setMeeting] = useState<Dayjs>(toPicker(start, tz));
  const [busy, setBusy] = useState(false);
  const valid = to.isAfter(from);
  const send = async () => {
    setBusy(true);
    try {
      onSent(await inviteApi.propose(messageId, answer, fromPicker(from, tz).toISOString(), fromPicker(to, tz).toISOString(), recurring ? meeting.format("YYYY-MM-DD") : null));
      message.success(t("invite.proposal.sent"));
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.actionFailed"));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal open title={t("invite.proposal.title")} onCancel={onClose} onOk={() => void send()} okText={t("invite.proposal.send")}
      okButtonProps={{ disabled: !valid, loading: busy }} destroyOnHidden>
      <Space direction="vertical" className="bm-full">
        {recurring && (
          <Space direction="vertical" size={2}>
            <Typography.Text>{t("invite.proposal.meeting")}</Typography.Text>
            {/* Choosing the meeting moves the proposed times to its day, keeping the hours. */}
            <DatePicker format={dates.date} allowClear={false} value={meeting} aria-label={t("invite.proposal.meeting")} onChange={(d) => {
              if (!d) return;
              const days = d.startOf("day").diff(meeting.startOf("day"), "day");
              setMeeting(d);
              setFrom(from.add(days, "day"));
              setTo(to.add(days, "day"));
            }} />
          </Space>
        )}
        <Space wrap>
          <DatePicker showTime={{ format: dates.time, minuteStep: 5 }} format={dates.dateTime} allowClear={false} value={from} aria-label={t("calendar.fields.start")}
            onChange={(d) => { if (d) { setTo(d.add(to.diff(from), "millisecond")); setFrom(d); } }} />
          <DatePicker showTime={{ format: dates.time, minuteStep: 5 }} format={dates.dateTime} allowClear={false} value={to} aria-label={t("calendar.fields.end")}
            onChange={(d) => d && setTo(d)} status={valid ? undefined : "error"} />
        </Space>
        {!valid && <Typography.Text type="danger">{t("calendar.fields.endAfterStart")}</Typography.Text>}
        <Radio.Group value={answer} onChange={(e) => setAnswer(e.target.value as "TENTATIVE" | "DECLINED")}>
          <Radio value="TENTATIVE">{t("invite.proposal.tentative")}</Radio>
          <Radio value="DECLINED">{t("invite.proposal.decline")}</Radio>
        </Radio.Group>
      </Space>
    </Modal>
  );
}

