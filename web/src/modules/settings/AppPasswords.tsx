import { Space, Typography } from "antd";
import { useTranslation } from "react-i18next";
import { BlueIdPortalNotice } from "../../auth/BlueIdPortalNotice";

// App passwords for mail programs are made and revoked in the BlueID portal (docs/13 3.5).
export function MailAppsSettings() {
  const { t } = useTranslation();
  return (
    <Space direction="vertical" className="bm-full">
      <Typography.Title level={5}>{t("mailApps.title")}</Typography.Title>
      <BlueIdPortalNotice what="appPasswords" />
    </Space>
  );
}
