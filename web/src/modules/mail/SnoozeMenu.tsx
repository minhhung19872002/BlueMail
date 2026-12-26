import { useState, type ReactNode } from "react";
import { Button, DatePicker, Dropdown, Modal, Tooltip } from "antd";
import { ClockCircleOutlined } from "@ant-design/icons";
import dayjs, { type Dayjs } from "dayjs";
import { useTranslation } from "react-i18next";
import { useMe, usePickerFormats, useUserFormat } from "../../session";
import { dateTime } from "../../format";
import { fromPicker, pickerToday } from "../../picker";
import { snoozePresets } from "./snooze";

/** "Snooze until…" with Gmail's presets and a date-time picker (PROMPT 6.5). */
export function SnoozeMenu({ onSnooze, trigger }: { onSnooze: (until: Date) => void; trigger?: ReactNode }) {
  const { t } = useTranslation();
  const me = useMe();
  const fmt = useUserFormat();
  const dates = usePickerFormats();
  const [picking, setPicking] = useState(false);
  const [custom, setCustom] = useState<Dayjs | null>(null);
  const presets = snoozePresets(dayjs(), me.timeZone || "UTC");

  return (
    <>
      <Dropdown trigger={["click"]} align={{ overflow: { shiftX: true, adjustY: true } }} menu={{
        items: [
          ...presets.map((p) => ({ key: p.key, label: <span className="bm-snooze-item"><span>{t(`snooze.${p.key}`)}</span><span className="bm-muted">{dateTime(p.at.toISOString(), fmt)}</span></span> })),
          { type: "divider" as const },
          { key: "pick", label: t("snooze.pick") },
        ],
        onClick: ({ key }) => {
          if (key === "pick") setPicking(true);
          else onSnooze(presets.find((p) => p.key === key)!.at.toDate());
        },
      }}>
        {trigger ?? <Tooltip title={t("snooze.title")}><Button type="text" icon={<ClockCircleOutlined />} aria-label={t("snooze.title")} data-shortcut="snooze" /></Tooltip>}
      </Dropdown>
      <Modal open={picking} title={t("snooze.pick")} onCancel={() => setPicking(false)} okButtonProps={{ disabled: !custom || fromPicker(custom, fmt.timeZone).isBefore(dayjs()) }}
        onOk={() => { if (custom) onSnooze(fromPicker(custom, fmt.timeZone).toDate()); setPicking(false); }}>
        <DatePicker showTime={{ format: dates.time, minuteStep: 5 }} format={dates.dateTime} value={custom} onChange={setCustom} className="bm-full"
          disabledDate={(d) => d.isBefore(pickerToday(fmt.timeZone))} aria-label={t("snooze.pick")} />
      </Modal>
    </>
  );
}
