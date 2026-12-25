import { App, List, Tag, Typography } from "antd";
import { useTranslation } from "react-i18next";
import { ApiError } from "../../api/client";
import { recallMessage, type RecallOutcome, type RecallResult } from "./mailApi";

const colors: Record<RecallOutcome, string> = { RECALLED: "success", PARTLY: "warning", READ: "warning", EXTERNAL: "default", GONE: "default", FAILED: "error" };

/** Recipients in the report: failures first, removed copies next, then the ones that could not be recalled. */
export function sortRecall(r: RecallResult): RecallResult["recipients"] {
  const order: RecallOutcome[] = ["FAILED", "RECALLED", "PARTLY", "READ", "EXTERNAL", "GONE"];
  return [...r.recipients].sort((a, b) => order.indexOf(a.outcome) - order.indexOf(b.outcome) || a.address.localeCompare(b.address));
}

/** Outlook "Recall This Message": confirm, recall, then show the recall report per recipient. */
export function useRecall(): (messageId: string) => void {
  const { t } = useTranslation();
  const { modal, message } = App.useApp();
  return (messageId: string) =>
    modal.confirm({
      title: t("mail.recall.title"),
      content: t("mail.recall.body"),
      okText: t("mail.recall.ok"),
      okButtonProps: { danger: true },
      onOk: async () => {
        try {
          const result = await recallMessage(messageId);
          modal.info({
            title: t("mail.recall.report"),
            width: 520,
            content: (
              <List size="small" dataSource={sortRecall(result)} locale={{ emptyText: t("mail.recall.none") }}
                renderItem={(r) => (
                  <List.Item>
                    <Typography.Text className="bm-recall-addr">{r.address}</Typography.Text>
                    <Tag color={colors[r.outcome]}>{t(`mail.recall.outcome.${r.outcome}`)}</Tag>
                  </List.Item>
                )} />
            ),
          });
        } catch (e) {
          message.error(e instanceof ApiError && e.title ? e.title : t("errors.actionFailed"));
        }
      },
    });
}
