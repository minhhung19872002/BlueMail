import type { DragEvent } from "react";
import { App, Tabs } from "antd";
import { useQueries, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import type { ConversationPage, LabelSummary } from "../../api/types";
import { dragType } from "./ConversationList";
import { listConversations, mailKeys, type Rows } from "./mailApi";
import { number } from "../../format";
import { useMe } from "../../session";
import { noActions, rulesApi, rulesKeys } from "../settings/rulesApi";
import type { Category } from "../settings/settingsApi";
import { holds, useMyAddresses } from "./useMyAddresses";
import { actUndoable } from "./undo";
import { useOwnMailbox } from "../../store/mailbox";

/** Who wrote last, other than the person: a rule for one's own address, after answering, sorted nothing of the sender's (BUG-664). */
export const lastSender = (addresses: string[], mine: string[]): string[] =>
  addresses.map((a) => a.toLowerCase()).filter((a) => !holds(mine, a)).slice(-1);

/** Unread mail of the Inbox in each tab that is not open. The label's own counter has archived mail too: it only says whether to ask. */
function useTabUnread(categories: Category[], active: Category, labels: LabelSummary[]): Partial<Record<Category, number>> {
  const inbox = labels.find((l) => l.systemKey === "INBOX");
  const asked = inbox && inbox.unread > 0
    ? categories.filter((c) => c !== active && (labels.find((l) => l.systemKey === `CATEGORY_${c}`)?.unread ?? 0) > 0) : [];
  const results = useQueries({
    queries: asked.map((c) => {
      const scope = { labelId: inbox!.id, q: `category:${c.toLowerCase()} is:unread` };
      return { queryKey: [...mailKeys.lists, "tab-unread", inbox!.id, c], queryFn: () => listConversations(scope, null, 1), staleTime: 30_000 };
    }),
  });
  return Object.fromEntries(asked.map((c, i) => [c, results[i]?.data?.total ?? 0]));
}

/**
 * Inbox tabs (PROMPT 6.6). Dropping conversations on another tab moves them there and offers a personal rule
 * for future mail from the same senders (a filter "from:… → category").
 */
export function InboxTabs({ categories, active, labels, onChange }: { categories: Category[]; active: Category; labels: LabelSummary[]; onChange: (c: Category) => void }) {
  const { t } = useTranslation();
  const { message, modal } = App.useApp();
  const qc = useQueryClient();
  const { mine } = useMyAddresses();
  const own = useOwnMailbox();
  const { locale } = useMe();
  const unreadIn = useTabUnread(categories, active, labels);
  const labelOf = (c: Category) => labels.find((l) => l.systemKey === `CATEGORY_${c}`);

  const senders = (rows: Rows): string[] => {
    const pages = qc.getQueriesData<ConversationPage>({ queryKey: mailKeys.lists }).map(([, d]) => d).filter((d): d is ConversationPage => !!d);
    const items = pages.flatMap((p) => p.items).filter((c) => (c.messageId ? rows.messageIds?.includes(c.messageId) : rows.threadIds?.includes(c.threadId)));
    return [...new Set(items.flatMap((c) => lastSender(c.participants.map((p) => p.address), mine)))];
  };

  const drop = (target: Category) => ({
    onDragOver: (e: DragEvent) => {
      if (e.dataTransfer.types.includes(dragType)) e.preventDefault();
    },
    onDrop: (e: DragEvent) => {
      const raw = e.dataTransfer.getData(dragType);
      const to = labelOf(target);
      const from = labelOf(active);
      if (!raw || !to || target === active) return;
      e.preventDefault();
      const rows = JSON.parse(raw) as Rows;
      const who = senders(rows);
      void actUndoable({ action: "moveTo", ...rows, labelId: to.id, fromLabelId: from?.id })
        .then(() => qc.invalidateQueries({ queryKey: mailKeys.lists }))
        .then(() => {
          if (who.length === 0 || !own) return;
          modal.confirm({
            title: t("tabs.ruleTitle", { tab: t(`filters.cat.${target}`) }),
            content: t("tabs.ruleBody", { senders: who.join(", ") }),
            okText: t("tabs.ruleYes"),
            cancelText: t("tabs.ruleNo"),
            onOk: async () => {
              await rulesApi.saveFilter({ id: null, criteria: `from:(${who.join(" OR ")})`, actions: { ...noActions, category: target }, isEnabled: true });
              await qc.invalidateQueries({ queryKey: rulesKeys.filters });
              message.success(t("tabs.ruleSaved"));
            },
          });
        });
    },
  });

  return (
    <Tabs
      className="bm-inbox-tabs"
      activeKey={active}
      onChange={(k) => onChange(k as Category)}
      tabBarGutter={20}
      items={categories.map((c) => {
        // The folder counts every tab's unread mail: the tab says where it is, as Outlook does on "Other".
        const unread = unreadIn[c] ?? 0;
        return { key: c, label: (
          <span {...drop(c)}>{t(`filters.cat.${c}`)}{unread > 0 && <span className="bm-tab-count" aria-label={t("labels.unreadCount", { count: unread })}>{number(unread, locale)}</span>}</span>
        ) };
      })}
    />
  );
}
