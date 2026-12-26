import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { MailOutlined } from "@ant-design/icons";
import { AttachItem } from "./AttachItem";
import { userLabels } from "../mail/labels";
import type { Labels } from "../../api/types";
import { useSettings } from "../settings/settingsApi";
import { followUpDue, type FollowUp } from "../tasks/tasksApi";
import { Alert, App, Button, Checkbox, DatePicker, Dropdown, Input, Modal, Progress, Select, Space, Spin, Tag, Tooltip, Typography, type MenuProps } from "antd";
import {
  ArrowDownOutlined, CloseOutlined, ControlOutlined, DeleteOutlined, DownOutlined, ExclamationOutlined, ExpandAltOutlined, ExportOutlined, FileTextOutlined, ImportOutlined, LockOutlined, MinusOutlined, PaperClipOutlined, ShrinkOutlined, SignatureOutlined,
} from "@ant-design/icons";
import type { Editor } from "@tiptap/react";
import type { PaneBox } from "./readingPane";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import dayjs, { type Dayjs } from "dayjs";
import { api, ApiError } from "../../api/client";
import { failureText } from "../../api/failure";
import { uploadFile, type UploadHandle } from "../../api/uploads";
import { bytes, dateTime } from "../../format";
import { fromPicker, pickerToday } from "../../picker";
import { useMe, usePickerFormats, useUserFormat } from "../../session";
import { useUi } from "../../store/ui";
import { mailKeys } from "../mail/mailApi";
import { confidentialDays } from "../mail/confidentialApi";
import { addMentioned, asGuid, scheduleSuggestions, sendWarnings, toEditorHtml, toStoredHtml, picturesIn, sentAsFiles, type Recipient, type SendWarning } from "./compose";
import { fontFamilies, fontSizes } from "./editorPalette";
import { composeApi, emptyDraft, type DraftAttachment, type DraftState, sensitivities } from "./composeApi";
import { MailEditor } from "./LazyMailEditor";
import { RecipientField, type RecipientFieldName, type TypedRecipients } from "./RecipientField";
import { CustomChoices, votingPresets, type VotingPreset } from "../mail/Voting";
import { useCompose, type ComposeWindowState } from "./composeStore";
import { DraftSaver } from "./draftSaver";
import { useDraftState } from "./useDraftState";
import { SmimeButtons, SmimeRecipientsWarning } from "./SmimeCompose";
import { useOnce } from "../../useOnce";
import { watchUnsaved } from "./unsaved";
import { DriveAttachButton, driveErrorText, driveLinkHtml, driveShareProblems, uploadFromDrive } from "./DriveAttach";
import { focusField } from "../../dialogFocus";

const linkThreshold = 25 * 1024 * 1024;

interface Uploading {
  key: string;
  name: string;
  sent: number;
  total: number;
  handle: UploadHandle;
}

/** One compose window (PROMPT 6.4). */
export function ComposeWindow({ w, pane = null, hasPane = false }: { w: ComposeWindowState; pane?: PaneBox | null; hasPane?: boolean }) {
  const { t } = useTranslation();
  const { message, modal, notification } = App.useApp();
  const me = useMe();
  const fmt = useUserFormat();
  const dates = usePickerFormats();
  const qc = useQueryClient();
  const undoSeconds = useUi((s) => s.undoSeconds);
  const { close, update, open } = useCompose();
  const { state, load, change, latest } = useDraftState();
  const mine = useMemo(() => composeApi.in(w.mailboxId), [w.mailboxId]);
  const [saver] = useState(() => new DraftSaver(w.draftId, (id, version, s) => mine.save(id, version, { ...s, html: toStoredHtml(s.html) })));
  const [savedAt, setSavedAt] = useState<string | null>(null);
  // Why the last send of this draft failed for good (BUG-112): it came back to Drafts.
  const [sendError, setSendError] = useState<string | null>(null);
  const [showCc, setShowCc] = useState(false);
  // Outlook "Direct replies to" opened from the message options (shown anyway when the draft has Reply-To).
  const [replyToOpen, setReplyToOpen] = useState(false);
  const [uploading, setUploading] = useState<Uploading[]>([]);
  const [driveCopying, setDriveCopying] = useState(0);
  const previews = useRef(new Map<string, string>());
  const editorRef = useRef<Editor | null>(null);
  const [scheduleOpen, setScheduleOpen] = useState(false);
  const [custom, setCustom] = useState<Dayjs | null>(null);
  const fromOptions = useQuery({ queryKey: ["fromOptions", w.mailboxId], queryFn: mine.fromOptions, staleTime: 300_000 });
  const signatures = useQuery({ queryKey: ["signatures"], queryFn: composeApi.signatures, staleTime: 60_000 });
  const settings = useSettings();
  const templates = useQuery({ queryKey: ["templates"], queryFn: composeApi.templates, staleTime: 60_000 });

  // Load: an existing draft, or a new state (reply/forward prefill or empty) with the default signature.
  useEffect(() => {
    let cancelled = false;
    (async () => {
      let s: DraftState;
      if (w.draftId) {
        const d = await mine.get(w.draftId);
        saver.version = d.version;
        if (!cancelled) setSendError(d.sendError ?? null);
        s = d.state;
      } else {
        s = w.initial ?? emptyDraft();
        // Outlook "Compose messages in this format": new messages start as plain text when chosen.
        if (!w.initial && settings?.composeFormat === "PLAIN") s = { ...s, plainText: true };
        const sigs = signatures.data ?? (await composeApi.signatures().catch(() => []));
        const isReply = s.mode === "reply" || s.mode === "replyAll" || s.mode === "forward";
        const sig = sigs.find((x) => (isReply ? x.isDefaultReply : x.isDefaultNew) && (!x.fromAddress || x.fromAddress === s.from)) ?? null;
        if (sig) {
          const block = `<p></p><div class="bm-signature">--<br>${sig.html}</div>`;
          // Above the quoted text for replies (Gmail's default), at the end otherwise.
          s = { ...s, html: isReply ? s.html.replace(/^<p><\/p>/, `<p></p>${block}`) : (s.html || "<p></p>") + block };
        }
      }
      await Promise.all(picturesIn(s.html).map(async (id) => {
        const blob = await mine.picture(id).catch(() => null);
        if (blob) previews.current.set(id, URL.createObjectURL(blob));
      }));
      s = { ...s, html: toEditorHtml(s.html, (id) => previews.current.get(id)) };
      if (!cancelled) {
        load(s);
        setShowCc(s.cc.length > 0 || s.bcc.length > 0);
      }
    })().catch(() => {
      message.error(t("compose.loadFailed"));
      close(w.key);
    });
    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [w.key]);

  useEffect(() => () => previews.current.forEach((u) => URL.revokeObjectURL(u)), []);

  const patch = useCallback((p: Parameters<typeof change>[0]) => {
    saver.dirty = true;
    change(p);
  }, [change, saver]);

  /** A chip dragged into another field leaves the one it came from. */
  const moveOut = (r: Recipient, from: RecipientFieldName) => patch((s) => ({ [from]: (s[from] ?? []).filter((x) => x.address !== r.address) }));

  /** Saves the draft now (serialised: one save at a time). */
  const save = useCallback(async (): Promise<string | null> => {
    const before = saver.version;
    try {
      const id = await saver.save(latest);
      if (saver.version !== before) {
        update(w.key, { draftId: id });
        setSavedAt(new Date().toISOString());
      }
      return id;
    } catch (e) {
      if (e instanceof ApiError && e.code === "draft_changed") message.warning(t("compose.changedElsewhere"));
      throw e;
    }
  }, [saver, latest, message, t, update, w.key]);

  // Autosave a few seconds after the last change (PROMPT 6.4).
  useEffect(() => {
    const h = window.setInterval(() => {
      if (saver.dirty) void save().catch(() => undefined);
    }, 3000);
    return () => window.clearInterval(h);
  }, [save, saver]);

  const onItsWay = useRef(false);
  onItsWay.current = uploading.length > 0 || driveCopying > 0;
  useEffect(() => watchUnsaved(w.key, {
    any: () => saver.dirty || onItsWay.current,
    save: async () => (await saver.finish(latest)) && !onItsWay.current,
  }), [w.key, saver, latest]);

  const onImage = useCallback(async (file: File) => {
    return new Promise<{ id: string; url: string } | null>((resolve) => {
      const key = crypto.randomUUID();
      const handle = uploadFile(file, {
        progress: (sent, total) => setUploading((u) => u.map((x) => (x.key === key ? { ...x, sent, total } : x))),
        done: (id) => {
          setUploading((u) => u.filter((x) => x.key !== key));
          const url = URL.createObjectURL(file);
          previews.current.set(id, url);
          patch((s) => ({ attachments: [...s.attachments, { kind: "upload", uploadId: asGuid(id), messageId: null, partPath: null, fileName: file.name, contentType: file.type, size: file.size, inline: true }] }));
          resolve({ id, url });
        },
        error: () => {
          setUploading((u) => u.filter((x) => x.key !== key));
          message.error(t("compose.uploadFailed", { name: file.name }));
          resolve(null);
        },
      });
      setUploading((u) => [...u, { key, name: file.name, sent: 0, total: file.size, handle }]);
    });
  }, [message, patch, t]);

  const [attachingItem, setAttachingItem] = useState(false);
  const attachFiles = (files: FileList | File[] | null) => {
    for (const file of [...(files ?? [])]) {
      const key = crypto.randomUUID();
      const handle = uploadFile(file, {
        progress: (sent, total) => setUploading((u) => u.map((x) => (x.key === key ? { ...x, sent, total } : x))),
        done: (id) => {
          setUploading((u) => u.filter((x) => x.key !== key));
          patch((s) => ({ attachments: [...s.attachments, { kind: "upload", uploadId: asGuid(id), messageId: null, partPath: null, fileName: file.name, contentType: file.type || "application/octet-stream", size: file.size, inline: false }] }));
        },
        error: () => {
          setUploading((u) => u.filter((x) => x.key !== key));
          message.error(t("compose.uploadFailed", { name: file.name }));
        },
      });
      setUploading((u) => [...u, { key, name: file.name, sent: 0, total: file.size, handle }]);
    }
  };

  const typed: TypedRecipients = useRef({});
  const unfinished = useRef<Partial<Record<RecipientFieldName, string>>>({});

  // One send at a time: the second of two was refused, and an error was shown for a message that had gone (BUG-649).
  const [sending, once] = useOnce();
  const send = (opts: { scheduleAt?: Date; archive?: boolean }) => once(() => sendNow(opts));
  const sendNow = async (opts: { scheduleAt?: Date; archive?: boolean }) => {
    if (uploading.length > 0 || driveCopying > 0) {
      message.warning(t("compose.waitUploads"));
      return;
    }
    // An address still in the box was left out without a word (BUG-652).
    const wrong = Object.values(typed.current).map((finish) => finish()).filter(Boolean);
    if (wrong.length > 0) {
      message.error(t("compose.invalidAddress", { text: wrong.join(", ") }));
      return;
    }
    const state = latest();
    if (!state) return;
    const recipients = [...state.to, ...state.cc, ...state.bcc];
    if (recipients.length === 0) {
      message.warning(t("compose.noRecipients"));
      return;
    }
    const warnings = sendWarnings({
      subject: state.subject, html: state.html, attachments: sentAsFiles(state).length, recipients, ourDomains: me.domains, mode: state.mode,
    });
    if (warnings.length > 0 && !(await confirmWarnings(warnings))) return;
    try {
      saver.dirty = true;
      const id = await save();
      if (!id) return;
      const r = await mine.send(id, { scheduleAt: opts.scheduleAt?.toISOString(), archive: opts.archive ?? false, undoSeconds });
      close(w.key);
      if (r.outgoingId.startsWith("offline-")) {
        // Offline mail (D32): it waits on this device and goes out when the connection is back.
        message.info(t("offline.queuedSend"));
        return;
      }
      await qc.invalidateQueries({ queryKey: mailKeys.lists });
      await qc.invalidateQueries({ queryKey: mailKeys.labels });
      const notShared = driveShareProblems(r.driveShares);
      if (notShared.length > 0) message.warning(t("compose.drive.notShared", { who: notShared.join(", ") }), 12);
      const reopen = async () => {
        try {
          const draft = await mine.cancel(r.outgoingId);
          notification.destroy(r.outgoingId);
          open({ draftId: draft, mailboxId: w.mailboxId });
          await qc.invalidateQueries({ queryKey: mailKeys.lists });
        } catch (e) {
          // The server says when it is too late; anything else (no connection) is not that: the message may still be waiting (BUG-602).
          message.error(failureText(e, t));
        }
      };
      notification.open({
        key: r.outgoingId,
        message: r.scheduled ? t("compose.scheduledFor", { when: dateTime(r.sendAt, fmt) }) : t("compose.sent"),
        btn: <Button size="small" type="link" onClick={() => void reopen()}>{r.scheduled ? t("compose.cancelSchedule") : t("compose.undo")}</Button>,
        duration: r.scheduled ? 8 : undoSeconds,
        placement: "bottomLeft",
      });
    } catch (e) {
      const code = e instanceof ApiError ? e.code : "";
      message.error(code && t(`compose.error.${code}`, { defaultValue: "" }) ? t(`compose.error.${code}`) : e instanceof ApiError && e.title ? e.title : t("errors.actionFailed"));
    }
  };

  const confirmWarnings = (warnings: SendWarning[]) =>
    new Promise<boolean>((resolve) => {
      modal.confirm({
        title: t("compose.warn.title"),
        content: <ul>{warnings.map((x) => <li key={x}>{t(`compose.warn.${x}`)}</li>)}</ul>,
        okText: t("compose.sendAnyway"),
        cancelText: t("compose.keepEditing"),
        onOk: () => resolve(true),
        onCancel: () => resolve(false),
      });
    });

  const confirmUnsaved = () =>
    new Promise<boolean>((resolve) => {
      modal.confirm({
        title: t("compose.notSaved"),
        content: t("compose.notSavedText"),
        okText: t("compose.closeAnyway"),
        okButtonProps: { danger: true },
        cancelText: t("compose.keepEditing"),
        onOk: () => resolve(true),
        onCancel: () => resolve(false),
      });
    });

  const discard = async () => {
    uploading.forEach((u) => u.handle.abort());
    close(w.key);
    const draftId = await saver.discard();
    if (draftId) {
      const deleted = await mine.discard(draftId).then(() => true, () => false);
      await qc.invalidateQueries({ queryKey: mailKeys.lists });
      await qc.invalidateQueries({ queryKey: mailKeys.labels });
      if (!deleted) {
        message.error(t("compose.discardFailed"));
        return;
      }
    }
    message.info(t("compose.discarded"));
  };

  const closeWindow = async () => {
    // A file still on its way would be missing from the draft (BUG-536).
    if (uploading.length > 0 || driveCopying > 0) {
      message.warning(t("compose.waitUploads"));
      return;
    }
    // What could not be saved exists only in this window: it closes when the person says so (BUG-532).
    if (!(await saver.finish(latest)) && !(await confirmUnsaved())) return;
    close(w.key);
    await qc.invalidateQueries({ queryKey: mailKeys.lists });
  };

  const now = new Date();
  // The time picked, unless it is past: the server sends such a message at once.
  const picked = custom && fromPicker(custom, fmt.timeZone);
  const later = picked && picked.isAfter(now) ? picked : null;
  const sendMenu: MenuProps = {
    items: [
      ...scheduleSuggestions(now, me.timeZone).map((s) => ({ key: "at:" + s.at.toISOString(), label: `${t(`compose.schedule.${s.key}`)} · ${dateTime(s.at.toISOString(), fmt)}` })),
      { key: "custom", label: t("compose.schedule.custom") },
      ...(state?.replyToMessageId ? [{ type: "divider" as const }, { key: "archive", label: t("compose.sendAndArchive") }] : []),
    ],
    onClick: ({ key }) => {
      if (key === "custom") setScheduleOpen(true);
      else if (key === "archive") void send({ archive: true });
      else if (key.startsWith("at:")) void send({ scheduleAt: new Date(key.slice(3)) });
    },
  };

  const title = state?.subject || t("compose.newMessage");
  if (w.minimized) {
    return (
      <div className="bm-compose bm-compose-min" role="dialog" aria-label={title}>
        <button type="button" className="bm-compose-head" onClick={() => update(w.key, { minimized: false })}>{title}</button>
        <Button size="small" type="text" icon={<CloseOutlined />} aria-label={t("compose.close")} onClick={() => void closeWindow()} />
      </div>
    );
  }

  return (
    <div
      className={`bm-compose${w.maximized ? " bm-compose-max" : pane ? " bm-compose-pane" : ""}`}
      style={pane && !w.maximized ? { insetBlockStart: pane.top, left: pane.left, inlineSize: pane.width, blockSize: pane.height } : undefined}
      role="dialog"
      aria-label={title}
      onKeyDown={(e) => {
        if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) {
          e.preventDefault();
          void send({});
        }
      }}
      onDragOver={(e) => e.dataTransfer.types.includes("Files") && e.preventDefault()}
      onDrop={(e) => {
        if (e.dataTransfer.files.length && !(e.target as HTMLElement).closest(".bm-editor")) {
          e.preventDefault();
          attachFiles(e.dataTransfer.files);
        }
      }}
    >
      <div className="bm-compose-bar">
        <span className="bm-compose-title">{title}</span>
        <Space size={0}>
          <Button size="small" type="text" icon={<MinusOutlined />} aria-label={t("compose.minimize")} onClick={() => update(w.key, { minimized: true })} />
          {hasPane && !w.maximized && (
            <Button size="small" type="text" icon={pane ? <ExportOutlined /> : <ImportOutlined />} aria-label={t(pane ? "compose.popOut" : "compose.popIn")}
              title={t(pane ? "compose.popOut" : "compose.popIn")} onClick={() => update(w.key, { floating: !!pane })} />
          )}
          <Button size="small" type="text" icon={w.maximized ? <ShrinkOutlined /> : <ExpandAltOutlined />} aria-label={w.maximized ? t("compose.restore") : t("compose.maximize")}
            onClick={() => update(w.key, { maximized: !w.maximized })} />
          <Button size="small" type="text" icon={<CloseOutlined />} aria-label={t("compose.close")} onClick={() => void closeWindow()} />
        </Space>
      </div>
      {!state ? (
        <Typography.Text type="secondary" className="bm-compose-loading">{t("compose.loading")}</Typography.Text>
      ) : (
        <>
          {sendError && <Alert className="bm-compose-alert" type="error" showIcon message={t("compose.notSent")} description={sendError}
            closable onClose={() => setSendError(null)} />}
          <SmimeRecipientsWarning state={state} />
          <div className="bm-compose-fields">
            {(fromOptions.data?.length ?? 0) > 1 && (
              <div className="bm-rcpt-field">
                <span className="bm-rcpt-label">{t("compose.from")}</span>
                <Select variant="borderless" className="bm-from" value={state.from ?? fromOptions.data?.[0]?.address} onChange={(v) => patch({ from: v })}
                  aria-label={t("compose.from")}
                  options={fromOptions.data?.map((o) => ({ value: o.address,
                    label: o.kind === "onBehalf" ? t("compose.onBehalfOf", { name: o.name, address: o.address }) : `${o.name} <${o.address}>` }))} />
              </div>
            )}
            <RecipientField label={t("compose.to")} field="to" value={state.to} onChange={(v) => patch({ to: v })} ourDomains={me.domains}
              autoFocus={state.mode === "new" || state.mode === "forward"} onMovedIn={moveOut} typed={typed} unfinished={unfinished} />
            {!showCc && <Button type="link" size="small" className="bm-cc-toggle" onClick={() => setShowCc(true)}>{t("compose.ccBcc")}</Button>}
            {showCc && (
              <>
                <RecipientField label={t("compose.cc")} field="cc" value={state.cc} onChange={(v) => patch({ cc: v })} ourDomains={me.domains}
                  onMovedIn={moveOut} typed={typed} unfinished={unfinished} />
                <RecipientField label={t("compose.bcc")} field="bcc" value={state.bcc} onChange={(v) => patch({ bcc: v })} ourDomains={me.domains}
                  onMovedIn={moveOut} typed={typed} unfinished={unfinished} />
              </>
            )}
            {(replyToOpen || (state.replyTo?.length ?? 0) > 0) && (
              // Outlook "Direct replies to": answers go to these addresses instead of From.
              <RecipientField label={t("compose.replyTo")} field="replyTo" value={state.replyTo ?? []} onChange={(v) => patch({ replyTo: v })}
                ourDomains={me.domains} autoFocus={replyToOpen && (state.replyTo?.length ?? 0) === 0} onMovedIn={moveOut} typed={typed} unfinished={unfinished} />
            )}
            <Input variant="borderless" className="bm-subject" value={state.subject} maxLength={998} placeholder={t("compose.subject")} aria-label={t("compose.subject")}
              onChange={(e) => patch({ subject: e.target.value })} />
          </div>
          <MailEditor initialHtml={state.html} onChange={(html) => patch({ html })} onImage={onImage} ariaLabel={t("compose.body")}
            onReady={(e) => { editorRef.current = e; }}
            onLinkPreview={settings?.linkPreview === false ? undefined : (url) => composeApi.linkPreview(url).catch(() => null)}
            defaultFont={{
              family: fontFamilies.find((f) => f.key.toUpperCase() === settings?.composeFontFamily)?.css,
              size: fontSizes.find((f) => f.key.toUpperCase() === settings?.composeFontSize)?.css || undefined,
            }}
            onMention={(p) => {
              // Outlook: mentioning someone adds them to To.
              patch((s) => ({ to: addMentioned(s.to, [...s.cc, ...s.bcc], { name: p.name, address: p.address }) }));
            }} />
          <AttachmentList attachments={sentAsFiles(state)} uploading={uploading}
            onRemove={(a) => patch((s) => ({ attachments: s.attachments.filter((x) => x !== a) }))}
            onCancel={(u) => { u.handle.abort(); setUploading((x) => x.filter((y) => y.key !== u.key)); }} />
          <div className="bm-compose-foot">
            <Space.Compact>
              <Button type="primary" loading={sending} onClick={() => void send({})}>{t("compose.send")}</Button>
              <Dropdown menu={sendMenu} trigger={["click"]}>
                <Button type="primary" icon={<DownOutlined />} aria-label={t("compose.moreSendOptions")} />
              </Dropdown>
            </Space.Compact>
            <Tooltip title={t("compose.attach")}>
              <Button type="text" icon={<PaperClipOutlined />} aria-label={t("compose.attach")} onClick={() => {
                const input = document.createElement("input");
                input.type = "file";
                input.multiple = true;
                input.onchange = () => attachFiles(input.files);
                input.click();
              }} />
            </Tooltip>
            {/* Outlook "Attach Item": a message from the mailbox, as .eml. */}
            <Tooltip title={t("compose.attachItem.title")}>
              <Button type="text" icon={<MailOutlined />} aria-label={t("compose.attachItem.title")} onClick={() => setAttachingItem(true)} />
            </Tooltip>
            <AttachItem mailboxId={w.mailboxId} open={attachingItem} onClose={() => setAttachingItem(false)}
              onPick={(a) => patch((s) => ({ attachments: [...s.attachments, a] }))} />
            <DriveAttachButton
              onLinks={(links) => {
                patch((s) => ({ driveLinks: [...(s.driveLinks ?? []), ...links] }));
                for (const l of links) editorRef.current?.chain().focus().insertContent(driveLinkHtml(l)).run();
              }}
              onCopy={(files) => {
                for (const f of files) {
                  setDriveCopying((n) => n + 1);
                  void uploadFromDrive(f.id, f.name)
                    .then((u) => patch((s) => ({ attachments: [...s.attachments, { kind: "upload", uploadId: asGuid(u.id), messageId: null, partPath: null,
                      fileName: u.fileName, contentType: u.contentType, size: u.length, inline: false }] })))
                    .catch((e: unknown) => void message.error(driveErrorText(e, t("compose.uploadFailed", { name: f.name }))))
                    .finally(() => setDriveCopying((n) => n - 1));
                }
              }} />
            {driveCopying > 0 && <Spin size="small" aria-label={t("compose.drive.copying")} />}
            <Dropdown trigger={["click"]} menu={{
              items: [
                ...(templates.data ?? []).map((tp) => ({ key: "ins:" + tp.id, label: t("compose.insertTemplate", { name: tp.name }) })),
                ...((templates.data?.length ?? 0) > 0 ? [{ type: "divider" as const }] : []),
                { key: "save", label: t("compose.saveAsTemplate") },
              ],
              onClick: ({ key }) => {
                if (key === "save") {
                  let name = state.subject || t("compose.newMessage");
                  modal.confirm({
                    title: t("compose.saveAsTemplate"),
                    content: <Input defaultValue={name} onChange={(e) => { name = e.target.value; }} aria-label={t("compose.templateName")} />,
                    onOk: async () => {
                      await composeApi.saveTemplate({ id: null, name, subject: state.subject, html: toStoredHtml(state.html) });
                      await qc.invalidateQueries({ queryKey: ["templates"] });
                      message.success(t("compose.templateSaved"));
                    },
                  });
                } else {
                  const tp = templates.data?.find((x) => "ins:" + x.id === key);
                  if (!tp) return;
                  if (!state.subject) patch({ subject: tp.subject });
                  editorRef.current?.chain().focus().insertContent(tp.html).run();
                }
              },
            }}>
              <Button type="text" icon={<FileTextOutlined />} aria-label={t("compose.templates")} />
            </Dropdown>
            {/* Outlook "Insert > Signature": one of my signatures at the cursor, or manage them. */}
            <Dropdown trigger={["click"]} menu={{
              items: [
                ...(signatures.data ?? []).map((sg) => ({ key: "sig:" + sg.id, label: sg.name })),
                ...((signatures.data?.length ?? 0) > 0 ? [{ type: "divider" as const }] : []),
                { key: "manage", label: t("compose.manageSignatures") },
              ],
              onClick: ({ key }) => {
                if (key === "manage") { window.open("/settings/signatures", "_blank"); return; }
                const sg = signatures.data?.find((x) => "sig:" + x.id === key);
                if (sg) editorRef.current?.chain().focus().insertContent(`<p>--<br>${sg.html}</p>`).run();
              },
            }}>
              <Tooltip title={t("compose.signature")}><Button type="text" icon={<SignatureOutlined />} aria-label={t("compose.signature")} /></Tooltip>
            </Dropdown>
            <SmimeButtons state={state} patch={patch} />
            <ConfidentialButton value={state.confidential ?? null} onChange={(v) => patch({ confidential: v })} />
            <MessageOptions onReplyTo={() => setReplyToOpen(true)} state={state} patch={patch} />
            <span className="bm-header-spacer" />
            {savedAt && <Typography.Text type="secondary" className="bm-saved">{t("compose.saved")}</Typography.Text>}
            <Tooltip title={t("compose.discard")}>
              <Button type="text" icon={<DeleteOutlined />} aria-label={t("compose.discard")} onClick={() => void discard()} />
            </Tooltip>
          </div>
          <Modal open={scheduleOpen} title={t("compose.schedule.custom")} onCancel={() => setScheduleOpen(false)} okButtonProps={{ disabled: !later }}
            onOk={() => {
              if (!later) return;
              setScheduleOpen(false);
              void send({ scheduleAt: later.toDate() });
            }}>
            <DatePicker showTime={{ format: dates.time }} format={dates.dateTime} value={custom} onChange={setCustom} disabledDate={(d) => d.isBefore(pickerToday(fmt.timeZone), "day")} className="bm-full" />
            <Typography.Paragraph type="secondary" className="bm-hint">{t("compose.schedule.zone", { zone: me.timeZone })}</Typography.Paragraph>
          </Modal>
        </>
      )}
    </div>
  );
}

/** Outlook's message options: Importance high / low and "Request a read receipt". */
function MessageOptions({ state, patch, onReplyTo }: { state: DraftState; patch: (p: Partial<DraftState>) => void; onReplyTo: () => void }) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const dates = usePickerFormats();
  const importance = state.importance ?? "normal";
  const [custom, setCustom] = useState(false);
  const voting = state.votingOptions ?? null;
  const presetOptions = (p: VotingPreset) => t(`vote.preset.${p}`).split(";");
  const votingKey = voting ? votingPresets.find((p) => presetOptions(p).join(";") === voting.join(";")) ?? "custom" : null;
  const sensitivity = state.sensitivity ?? "normal";
  const [expiring, setExpiring] = useState(false);
  const selected = [...(importance !== "normal" ? [importance] : []), ...(state.readReceipt ? ["receipt"] : []), ...(state.deliveryReceipt ? ["delivery"] : []), ...(votingKey ? [`vote:${votingKey}`] : []),
    ...(sensitivity !== "normal" ? [`sens:${sensitivity}`] : []), ...(state.expiresAt ? ["expires"] : []), ...(state.recipientFlag ? ["rflag"] : []),
    ...(state.plainText ? ["plain"] : []), ...(state.saveSentLabelId ? [`sent:${state.saveSentLabelId}`] : [])];
  // Outlook "Save Sent Item To": the mailbox's own folders (labels).
  const labelsQuery = useQuery({ queryKey: mailKeys.labels, queryFn: () => api.get<Labels>("/api/v1/mail/labels") });
  const folders = labelsQuery.data ? userLabels(labelsQuery.data.labels) : [];
  const icon = importance === "high" ? <ExclamationOutlined /> : importance === "low" ? <ArrowDownOutlined /> : <ControlOutlined />;
  return (
    <>
    <Dropdown trigger={["click"]} menu={{
      selectable: true,
      multiple: true,
      selectedKeys: selected,
      items: [
        { key: "high", icon: <ExclamationOutlined />, label: t("compose.importance.high") },
        { key: "low", icon: <ArrowDownOutlined />, label: t("compose.importance.low") },
        { type: "divider" },
        { key: "delivery", label: t("compose.deliveryReceipt") },
        { key: "receipt", label: t("compose.readReceipt") },
        { key: "replyTo", label: t("compose.directRepliesTo") },
        { type: "divider" },
        // Outlook "Use voting buttons".
        { key: "vote", label: t("vote.use"), children: [
          ...votingPresets.map((p) => ({ key: `vote:${p}`, label: presetOptions(p).join("; ") })),
          { key: "vote:custom", label: t("vote.custom") },
          ...(voting ? [{ type: "divider" as const }, { key: "vote:none", label: t("vote.none") }] : []),
        ] },
        // Outlook Message Options: "Sensitivity" and "Expires after".
        { key: "sens", label: t("compose.sensitivity.title"), children: sensitivities.map((v) => ({ key: `sens:${v}`, label: t(`compose.sensitivity.${v}`) })) },
        { key: "expires", label: state.expiresAt ? t("compose.expires.on", { date: dateTime(state.expiresAt, fmt) }) : t("compose.expires.set") },
        ...(folders.length > 0 ? [{ key: "sentTo", label: t("compose.saveSent.title"), children: [
          { key: "sent:none", label: t("compose.saveSent.sentOnly") },
          ...folders.map((l) => ({ key: `sent:${l.id}`, label: l.name })),
        ] }] : []),
        // Outlook "Format Text › Plain Text": no HTML is sent (formatting and pictures in the text are not kept).
        { key: "plain", label: t("compose.plainText") },
        // Outlook "Flag for Recipients": the message arrives flagged, with a follow-up due then.
        { key: "rflag", label: t("compose.recipientFlag.title"), children: [
          ...(["today", "tomorrow", "thisWeek", "nextWeek", "noDate"] as FollowUp[]).map((k) => ({ key: `rflag:${k}`, label: t(`mail.followUp.${k}`) })),
          ...(state.recipientFlag ? [{ type: "divider" as const }, { key: "rflag:none", label: t("compose.recipientFlag.clear") }] : []),
        ] },
      ],
      onClick: ({ key }) => {
        if (key.startsWith("sent:")) patch({ saveSentLabelId: key === "sent:none" ? null : key.slice(5) });
        else if (key === "plain") patch({ plainText: !state.plainText });
        else if (key === "rflag:none") patch({ recipientFlag: null, recipientFlagDue: null });
        else if (key.startsWith("rflag:")) {
          const due = followUpDue(key.slice(6) as FollowUp, pickerToday(fmt.timeZone).format("YYYY-MM-DD"));
          patch({ recipientFlag: t("compose.recipientFlag.followUp"), recipientFlagDue: due ? fromPicker(dayjs(due).hour(17), fmt.timeZone).toISOString() : null });
        }
        else if (key.startsWith("sens:")) patch({ sensitivity: key.slice(5) as DraftState["sensitivity"] });
        else if (key === "expires") { if (state.expiresAt) patch({ expiresAt: null }); else setExpiring(true); }
        else if (key === "vote:none") patch({ votingOptions: null });
        else if (key === "vote:custom") setCustom(true);
        else if (key.startsWith("vote:")) patch({ votingOptions: votingKey === key.slice(5) ? null : presetOptions(key.slice(5) as VotingPreset) });
        else if (key === "receipt") patch({ readReceipt: !state.readReceipt });
        else if (key === "delivery") patch({ deliveryReceipt: !state.deliveryReceipt });
        else if (key === "replyTo") onReplyTo();
        else if (key === "high" || key === "low") patch({ importance: importance === key ? "normal" : key });
      },
    }}>
      <Tooltip title={t("compose.options")}>
        <Button type={selected.length > 0 ? "link" : "text"} icon={icon} aria-label={t("compose.options")} />
      </Tooltip>
    </Dropdown>
    <CustomChoices open={custom} initial={voting ?? []} onClose={() => setCustom(false)}
      onSave={(options) => { setCustom(false); patch({ votingOptions: options }); }} />
    {expiring && (
      <Modal open title={t("compose.expires.set")} onCancel={() => setExpiring(false)} footer={null} destroyOnHidden afterOpenChange={focusField}>
        <DatePicker showTime={{ format: dates.time, minuteStep: 15 }} format={dates.dateTime} aria-label={t("compose.expires.set")}
          disabledDate={(d) => d.isBefore(pickerToday(fmt.timeZone), "day")}
          onChange={(d: Dayjs | null) => { if (d) { patch({ expiresAt: fromPicker(d, fmt.timeZone).toISOString() }); setExpiring(false); } }} />
      </Modal>
    )}
    </>
  );
}

/** Confidential mode toggle (Phase 12): link lifetime and whether the recipient needs a code sent by mail. */
function ConfidentialButton({ value, onChange }: { value: DraftState["confidential"] | null; onChange: (v: DraftState["confidential"] | null) => void }) {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);
  const [days, setDays] = useState(value?.expiresDays ?? 7);
  const [code, setCode] = useState(value?.requireCode ?? false);
  return (
    <>
      <Tooltip title={value ? t("confidential.on", { count: value.expiresDays }) : t("confidential.title")}>
        <Button type={value ? "link" : "text"} icon={<LockOutlined />} aria-pressed={!!value} aria-label={t("confidential.title")} onClick={() => setOpen(true)} />
      </Tooltip>
      <Modal open={open} title={t("confidential.title")} onCancel={() => setOpen(false)}
        footer={[
          value && <Button key="off" onClick={() => { onChange(null); setOpen(false); }}>{t("confidential.turnOff")}</Button>,
          <Button key="ok" type="primary" onClick={() => { onChange({ expiresDays: days, requireCode: code }); setOpen(false); }}>{t("confidential.apply")}</Button>,
        ]}>
        <Space direction="vertical">
          <Typography.Paragraph type="secondary">{t("confidential.explain")}</Typography.Paragraph>
          <label>
            {t("confidential.expiry")}{" "}
            <Select value={days} onChange={setDays} style={{ minWidth: 160 }}
              options={confidentialDays.map((d) => ({ value: d, label: t("confidential.days", { count: d }) }))} />
          </label>
          <Checkbox checked={code} onChange={(e) => setCode(e.target.checked)}>{t("confidential.requireCode")}</Checkbox>
        </Space>
      </Modal>
    </>
  );
}

function AttachmentList({ attachments, uploading, onRemove, onCancel }: {
  attachments: DraftAttachment[];
  uploading: Uploading[];
  onRemove: (a: DraftAttachment) => void;
  onCancel: (u: Uploading) => void;
}) {
  const { t } = useTranslation();
  const me = useMe();
  if (attachments.length === 0 && uploading.length === 0) return null;
  return (
    <div className="bm-compose-atts" aria-label={t("mail.attachments")}>
      {attachments.map((a) => (
        <Tag key={(a.uploadId ?? "") + (a.partPath ?? "") + a.fileName} closable onClose={() => onRemove(a)} icon={<PaperClipOutlined />}>
          {a.fileName} · {bytes(a.size, me.locale)}{a.size > linkThreshold ? ` · ${t("compose.sentAsLink")}` : ""}
        </Tag>
      ))}
      {uploading.map((u) => (
        <div key={u.key} className="bm-upload-row">
          <span className="bm-upload-name">{u.name}</span>
          <Progress percent={u.total ? Math.round((u.sent / u.total) * 100) : 0} size="small" className="bm-upload-progress" aria-label={t("common.progress")} />
          <Button size="small" type="text" icon={<CloseOutlined />} aria-label={t("compose.cancelUpload", { name: u.name })} onClick={() => onCancel(u)} />
        </div>
      ))}
    </div>
  );
}
