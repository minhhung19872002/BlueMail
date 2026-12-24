import { useState } from "react";
import { DatePicker, Form, Modal, Typography } from "antd";
import { type Dayjs } from "dayjs";
import { useTranslation } from "react-i18next";
import { useUserFormat } from "../../session";
import { fromPicker, pickerToday } from "../../picker";
import { customFollowUp } from "./tasksApi";

/** Outlook Flag > Custom…: a due date and a reminder time for the follow-up task. */
export function FollowUpCustom({ open, onCancel, onOk }: {
  open: boolean; onCancel: () => void; onOk: (v: { dueDate: string | null; reminderAt: string | null }) => void;
}) {
  const { t } = useTranslation();
  const tz = useUserFormat().timeZone;
  const [due, setDue] = useState<Dayjs | null>(pickerToday(tz).add(1, "day"));
  const [remind, setRemind] = useState<Dayjs | null>(null);
  const value = customFollowUp(due ? due.format("YYYY-MM-DD") : null, remind ? fromPicker(remind, tz).toISOString() : null, Date.now());
  return (
    <Modal open={open} title={t("mail.followUp.customTitle")} onCancel={onCancel} okButtonProps={{ disabled: !value }}
      onOk={() => { if (value) onOk(value); }} destroyOnHidden>
      <Form layout="vertical">
        <Form.Item label={t("tasks.fields.due")}>
          <DatePicker value={due} onChange={setDue} className="bm-full" aria-label={t("tasks.fields.due")} />
        </Form.Item>
        <Form.Item label={t("tasks.fields.remind")} help={remind && !value ? t("mail.followUp.remindPast") : undefined}
          validateStatus={remind && !value ? "error" : undefined}>
          <DatePicker showTime={{ format: "HH:mm", minuteStep: 5 }} format="YYYY-MM-DD HH:mm" value={remind} onChange={setRemind} className="bm-full"
            disabledDate={(d) => d.isBefore(pickerToday(tz))} aria-label={t("tasks.fields.remind")} />
        </Form.Item>
        <Typography.Text type="secondary">{t("mail.followUp.customHint")}</Typography.Text>
      </Form>
    </Modal>
  );
}
