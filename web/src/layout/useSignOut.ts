import { useCallback } from "react";
import { useTranslation } from "react-i18next";
import { signOut } from "../auth/auth";
import { forgetUnsaved, saveAllDrafts } from "../modules/compose/unsaved";
import { emptyOwnTrash } from "../modules/mail/mailApi";
import { useSettings } from "../modules/settings/settingsApi";
import { offlineMail } from "../offline/instance";
import { useAsk } from "../useAsk";

/**
 * Signing out, the same from the account menu and the ribbon (BUG-659): messages being written are saved and mail written without a
 * connection goes out first; what could not is lost only when the person says so (BUG-658).
 */
export function useSignOut(): () => Promise<void> {
  const { t } = useTranslation();
  const ask = useAsk();
  const emptyTrash = useSettings()?.emptyTrashOnSignOut === true;
  return useCallback(async () => {
    const saved = await saveAllDrafts();
    if (offlineMail.snapshot().pending > 0) await offlineMail.start().catch(() => undefined);
    if ((!saved || offlineMail.snapshot().pending > 0) && !(await ask(t("auth.unsavedTitle"), t("auth.unsavedBody"), t("nav.signOut")))) return;
    forgetUnsaved();
    // Outlook "Empty my Deleted Items folder when signing out": the background job deletes Trash forever, then sign-out.
    if (emptyTrash) await emptyOwnTrash().catch(() => undefined);
    await signOut();
  }, [t, ask, emptyTrash]);
}
