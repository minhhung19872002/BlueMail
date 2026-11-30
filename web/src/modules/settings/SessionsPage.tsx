import { Typography } from "antd";
import { useTranslation } from "react-i18next";
import { BlueIdPortalNotice } from "../../auth/BlueIdPortalNotice";

// Password, two-step verification and signed-in devices are BlueID's (docs/00 D37 decision 2).
export function SessionsPage() {
  const { t } = useTranslation();
  return (
    <section aria-labelledby="sessions-title">
      <Typography.Title level={4} id="sessions-title">{t("sessions.title")}</Typography.Title>
      <BlueIdPortalNotice what="security" />
    </section>
  );
}
