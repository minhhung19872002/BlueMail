import { useState } from "react";
import { Button, Form, Select, Space, Switch, Typography } from "antd";
import { useTranslation } from "react-i18next";
import { bytes, dateTime } from "../format";
import { useMe, useUserFormat } from "../session";
import { offlineMail, useOffline } from "./instance";
import { deviceOffline, OfflineDays, setDeviceOffline, type DeviceOffline } from "./store";

/** Settings > General "Offline" (like Outlook on the web): on for this device, how many days, what it takes. */
export function OfflineSettings() {
  const { t } = useTranslation();
  const me = useMe();
  const fmt = useUserFormat();
  const state = useOffline();
  const [device, setDevice] = useState<DeviceOffline>(deviceOffline);

  const change = (next: DeviceOffline) => {
    setDeviceOffline(next);
    setDevice(next);
    void (next.enabled ? offlineMail.start() : offlineMail.replay().then(() => offlineMail.wipe()));
  };

  return (
    <Form.Item label={t("offline.title")} extra={t("offline.hint")}>
      <Space direction="vertical">
        <Space wrap>
          <Switch checked={device.enabled} disabled={state.offline} aria-label={t("offline.enable")}
            onChange={(enabled) => change({ ...device, enabled })} />
          <span>{t("offline.enable")}</span>
          <Select size="small" style={{ minInlineSize: 140 }} value={device.days} disabled={!device.enabled || state.offline} aria-label={t("offline.days")}
            options={OfflineDays.map((d) => ({ value: d, label: t("offline.daysN", { count: d }) }))}
            onChange={(days: DeviceOffline["days"]) => change({ ...device, days })} />
        </Space>
        {state.status === "disabled" && <Typography.Text type="warning">{t("offline.disabledByOrg")}</Typography.Text>}
        {device.enabled && state.status !== "disabled" && (
          <Typography.Text type="secondary" className="bm-offline-status">
            {state.status === "syncing" ? t("offline.syncing") : t("offline.status", {
              count: state.conversations, used: bytes(state.usedBytes, me.locale), limit: bytes(state.limitBytes, me.locale),
            })}
            {state.lastSync && " · " + t("offline.lastSync", { when: dateTime(state.lastSync, fmt) })}
          </Typography.Text>
        )}
        {device.enabled && state.status === "ready" && !state.offline && (
          <Button size="small" onClick={() => void offlineMail.sync()}>{t("offline.syncNow")}</Button>
        )}
      </Space>
    </Form.Item>
  );
}
