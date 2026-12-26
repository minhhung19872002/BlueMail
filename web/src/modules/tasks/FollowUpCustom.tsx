import { useState } from "react";
import { DatePicker, Form, Modal, Typography } from "antd";
import { type Dayjs } from "dayjs";
import { useTranslation } from "react-i18next";
import { usePickerFormats, useUserFormat } from "../../session";
import { fromPicker, pickerToday } from "../../picker";
import { customFollowUp } from "./tasksApi";

interface Props {
  onCancel: () => void;
  onOk: (v: { dueDate: string | null; reminderAt: string | null }) => void;
}

/**
 * Outlook Flag > Custom…: a due date and a reminder time for the follow-up task. The ribbon keeps this mounted: each opening is a
 * new dialog, or it would offer the dates chosen for the message before (BUG-761).
 */
export function FollowUpCustom({ open, ...rest }: Props & { open: boolean }) {
  return open ? <FollowUpDialog {...rest} /> : null;
}

function FollowUpDialog({ onCancel, onOk }: Props) {
  const { t } = useTranslation();
  const tz = useUserFormat().timeZone;
  const dates = usePickerFormats();
  const [due, setDue] = useState<Dayjs | null>(pickerToday(tz).add(1, "day"));
  const [remind, setRemind] = useState<Dayjs | null>(null);
  const value = customFollowUp(due ? due.format("YYYY-MM-DD") : null, remind ? fromPicker(remind, tz).toISOString() : null, Date.now());
  return (
    <Modal open title={t("mail.followUp.customTitle")} onCancel={onCancel} okButtonProps={{ disabled: !value }}
      onOk={() => { if (value) onOk(value); }}>
      <Form layout="vertical">
        <Form.Item label={t("tasks.fields.due")}>
          <DatePicker format={dates.date} value={due} onChange={setDue} className="bm-full" aria-label={t("tasks.fields.due")} />
        </Form.Item>
        <Form.Item label={t("tasks.fields.remind")} help={remind && !value ? t("mail.followUp.remindPast") : undefined}
          validateStatus={remind && !value ? "error" : undefined}>
          <DatePicker showTime={{ format: dates.time, minuteStep: 5 }} format={dates.dateTime} value={remind} onChange={setRemind} className="bm-full"
            disabledDate={(d) => d.isBefore(pickerToday(tz))} aria-label={t("tasks.fields.remind")} />
        </Form.Item>
        <Typography.Text type="secondary">{t("mail.followUp.customHint")}</Typography.Text>
      </Form>
    </Modal>
  );
}
