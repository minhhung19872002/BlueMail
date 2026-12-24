import { Button, Result } from "antd";
import { useTranslation } from "react-i18next";
import { ApiError } from "../api/client";
import { signOut } from "../auth/auth";

/** The app cannot open: a refusal says why (locked mailbox, suspended organisation) and lets the person sign out (BUG-648). */
export function ProfileFailure({ error }: { error: unknown }) {
  const { t } = useTranslation();
  if (error instanceof ApiError && error.status === 403 && error.title) {
    return <Result status="403" title={error.title} extra={<Button onClick={() => void signOut()}>{t("nav.signOut")}</Button>} />;
  }
  return <Result status="error" title={t("errors.loadProfile")} />;
}
