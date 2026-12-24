import { useEffect, useRef, useState } from "react";
import { App, Button, Modal, Radio, Space, Tooltip, Typography } from "antd";
import { CloudOutlined } from "@ant-design/icons";
import { useTranslation } from "react-i18next";
import { useMe } from "../../session";
import { api, ApiError } from "../../api/client";

/** A file BlueDrive's picker hands back (docs/16 D2). */
export interface PickedDriveFile { id: string; name: string; sizeBytes: number; mimeType: string; webUrl: string }

export interface DriveLink { id: string; name: string; webUrl: string; role: "view" | "edit" }

export interface DriveUpload { id: string; fileName: string; contentType: string; length: number }

/** Outlook "Attach as copy": the server copies the file from Drive into an upload of the person. */
export const uploadFromDrive = (fileId: string, name: string) => api.post<DriveUpload>("/api/v1/mail/uploads/from-drive", { fileId, name });

const escapeHtml = (s: string) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");

/** The link put in the text for a shared file (the recipients' access is given when the message is sent). */
export const driveLinkHtml = (f: { name: string; webUrl: string }) => `<p><a href="${escapeHtml(f.webUrl)}">${escapeHtml(f.name)}</a></p>`;

/**
 * "Attach from BlueDrive" (Outlook "Browse cloud locations"): Drive's picker opens in a popup and answers with postMessage, which is
 * taken only from Drive's own origin; then the person chooses "Share link" (view or edit) or "Attach a copy", as Outlook asks.
 */
export function DriveAttachButton({ onLinks, onCopy }: { onLinks: (links: DriveLink[]) => void; onCopy: (files: PickedDriveFile[]) => void }) {
  const { t } = useTranslation();
  const me = useMe();
  const { message } = App.useApp();
  const [picked, setPicked] = useState<PickedDriveFile[] | null>(null);
  const [how, setHow] = useState<"view" | "edit" | "copy">("view");
  const popup = useRef<Window | null>(null);
  const driveWeb = me.driveWebUrl ?? null;

  useEffect(() => {
    if (!driveWeb) return;
    const origin = new URL(driveWeb).origin;
    const onMessage = (e: MessageEvent) => {
      if (e.origin !== origin || e.source !== popup.current) return;
      const data = e.data as { type?: string; files?: PickedDriveFile[] } | null;
      if (data?.type === "bluedrive.picker.picked" && Array.isArray(data.files) && data.files.length > 0) {
        setHow("view");
        setPicked(data.files);
      }
      if (data?.type === "bluedrive.picker.picked" || data?.type === "bluedrive.picker.cancelled") popup.current = null;
    };
    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, [driveWeb]);

  if (!driveWeb) return null;

  const open = () => {
    popup.current = window.open(`${driveWeb}/picker?origin=${encodeURIComponent(location.origin)}&multiple=1`, "bluedrive-picker", "width=720,height=640");
    if (!popup.current) message.warning(t("compose.drive.popupBlocked"));
  };

  const confirm = () => {
    const files = picked ?? [];
    setPicked(null);
    if (how === "copy") onCopy(files);
    else onLinks(files.map((f) => ({ id: f.id, name: f.name, webUrl: f.webUrl, role: how })));
  };

  return (
    <>
      <Tooltip title={t("compose.drive.attach")}>
        <Button type="text" icon={<CloudOutlined />} aria-label={t("compose.drive.attach")} onClick={open} />
      </Tooltip>
      <Modal open={picked !== null} title={t("compose.drive.howTitle")} okText={t("compose.drive.ok")} cancelText={t("common.cancel")}
        onOk={() => confirm()} onCancel={() => setPicked(null)} destroyOnHidden>
        <Typography.Paragraph>{(picked ?? []).map((f) => f.name).join(", ")}</Typography.Paragraph>
        <Radio.Group value={how} onChange={(e) => setHow(e.target.value as typeof how)}>
          <Space direction="vertical">
            <Radio value="view">{t("compose.drive.linkView")}</Radio>
            <Radio value="edit">{t("compose.drive.linkEdit")}</Radio>
            <Radio value="copy">{t("compose.drive.copy")}</Radio>
          </Space>
        </Radio.Group>
      </Modal>
    </>
  );
}

/** Tells the sender who will not be able to open the linked files (BlueDrive refused them access). */
export function driveShareProblems(shares: { email: string; outcome: string }[] | undefined) {
  return [...new Set((shares ?? []).filter((s) => s.outcome === "refused").map((s) => s.email))];
}

export const driveErrorText = (e: unknown, fallback: string) => (e instanceof ApiError && e.title ? e.title : fallback);
