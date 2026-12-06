import { useEffect, useState, useSyncExternalStore } from "react";
import { network, signedBlob } from "../api/client";
import type { Attachment } from "../api/types";
import { IndexedDbBackend } from "./backend";
import { OfflineMail, type OfflineState } from "./store";

/** The offline copy of this browser (one per device; the network layer and the UI share it). */
export const offlineMail = new OfflineMail(new IndexedDbBackend(), {
  get: (path) => network.get(path),
  post: (path, body) => network.post(path, body),
  delete: (path) => network.delete(path),
});

export function useOffline(): OfflineState {
  return useSyncExternalStore(offlineMail.subscribe, offlineMail.snapshot);
}

/**
 * An attachment's links: the server's while online (and, when the copy is on, the file is kept once the person opens it);
 * offline, a local link to the kept file, or none ("only attachments already opened").
 */
export function useAttachmentLinks(a: Attachment, threadId: string): { view: string | null; download: string | null; remember: () => void } {
  const state = useOffline();
  const [local, setLocal] = useState<string | null>(null);
  useEffect(() => {
    if (!state.offline || !offlineMail.hasAttachment(a.id)) return;
    let url: string | null = null;
    void offlineMail.attachment(a.id).then((blob) => {
      if (blob) setLocal((url = URL.createObjectURL(blob)));
    });
    return () => {
      if (url) URL.revokeObjectURL(url);
      setLocal(null);
    };
  }, [state.offline, a.id]);
  const remember = () => {
    const src = a.viewUrl ?? a.downloadUrl;
    if (state.offline || !offlineMail.usable || !src || offlineMail.hasAttachment(a.id)) return;
    void signedBlob(src).then((blob) => offlineMail.rememberAttachment(a.id, threadId, a.fileName ?? "", blob)).catch(() => undefined);
  };
  if (state.offline) return { view: local, download: local, remember };
  return { view: a.viewUrl, download: a.downloadUrl, remember };
}
