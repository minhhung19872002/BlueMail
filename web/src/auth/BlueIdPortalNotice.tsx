import { Alert } from "antd";
import { useTranslation } from "react-i18next";
import { config } from "../config";

/**
 * With BlueID (docs/00 D37 decision 2) people, passwords, two-step verification, sessions and app passwords are managed in the
 * BlueID portal; BlueMail shows where.
 */
export function BlueIdPortalNotice({ what }: { what: "people" | "security" | "appPasswords" | "resources" | "groups" }) {
  const { t } = useTranslation();
  const portal = config().blueIdPortal;
  return (
    <Alert type="info" showIcon message={t(`blueid.${what}`)}
      description={portal ? <a href={portal} target="_blank" rel="noopener noreferrer">{t("blueid.open")}</a> : undefined} />
  );
}
