import { useState } from "react";
import { useNavigate, useParams, useSearchParams } from "react-router-dom";
import { DatePicker, Grid, Select, Spin, Tag, Typography } from "antd";
import dayjs from "dayjs";
import { CalendarOutlined, FilterOutlined, MailOutlined } from "@ant-design/icons";
import type { ListSort } from "../../api/types";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { api } from "../../api/client";
import type { Labels } from "../../api/types";
import { useUi } from "../../store/ui";
import { systemViews } from "./labels";
import { ConversationList } from "./ConversationList";
import { ThreadView } from "./ThreadView";
import { mailKeys } from "./mailApi";
import { composeApi } from "../compose/composeApi";
import { useCompose } from "../compose/composeStore";
import { setReadingPane } from "../compose/readingPane";
import { InboxTabs } from "./InboxTabs";
import { NewSearchFolder, searchFolderPath } from "./SearchFolders";
import { bothQueries, jumpQuery } from "./mailView";
import { usePickerFormats, useUserFormat } from "../../session";
import { useSettings, type Category } from "../settings/settingsApi";

/**
 * A list (system view or user label) with its reading pane. The open conversation is in the URL (?t=), so
 * back/forward and shared links work; the pane sits right, below, or replaces the list (PROMPT 6.1).
 */
export function MailboxPage() {
  const { t } = useTranslation();
  const { label = "inbox", labelId, folderId } = useParams();
  const [search, setSearch] = useSearchParams();
  const pane = useUi((s) => s.readingPane);
  const screens = Grid.useBreakpoint();
  const labels = useQuery({ queryKey: mailKeys.labels, queryFn: () => api.get<Labels>("/api/v1/mail/labels") });
  const threadId = search.get("t");
  const messageId = threadId ? search.get("m") : null; // a row that is one message (conversation view off)
  const openCompose = useCompose((s) => s.open);
  const settings = useSettings();
  const [saving, setSaving] = useState(false);
  const navigate = useNavigate();
  const fmt = useUserFormat();
  const dates = usePickerFormats();

  if (!labels.data || (folderId && !settings)) return <Spin className="bm-list-spin" />;
  const all = labels.data.labels;
  // Outlook "Search Folders": a saved search, opened like a folder.
  const folder = folderId ? settings?.searchFolders.find((f) => f.id === folderId) : undefined;
  if (folderId && !folder) return <Typography.Text>{t("mail.labelNotFound")}</Typography.Text>;
  const query = folder ? folder.query : label === "search" ? search.get("q") ?? "" : "";
  const tabs = settings?.inboxCategories ?? [];
  const tab = (search.get("c") as Category | null) ?? "PRIMARY";
  // Quick filter above the list (Outlook "All / Unread"), kept in the URL like the open conversation.
  const filters = { all: "", unread: "is:unread", starred: "is:starred", toMe: "to:me", important: "is:important", attachments: "has:attachment" } as const;
  const filter = (search.get("f") ?? "all") in filters ? (search.get("f") ?? "all") as keyof typeof filters : "all";
  // Outlook "Jump to": the list from a chosen day back (a date list only), in the URL too.
  const jumpDay = search.get("j");
  const jump = jumpDay ? jumpQuery(jumpDay) : null;
  const filterQuery = [filters[filter], jump].filter(Boolean).join(" ");
  // Sort by (Outlook), kept in the URL: s=from-asc, s=size-desc…
  const [sortName, sortDir] = (search.get("s") ?? "date-desc").split("-");
  const sort = (["date", "from", "subject", "size"].includes(sortName ?? "") ? sortName : "date") as ListSort;
  const asc = sortDir === "asc";
  const view = labelId ? undefined : systemViews.find((v) => v.route === (query ? "all" : label));
  const userLabel = labelId ? all.find((l) => l.id === labelId) : undefined;
  const systemLabel = view?.systemKey ? all.find((l) => l.systemKey === view.systemKey) : undefined;
  const scopeLabelId = userLabel?.id ?? systemLabel?.id ?? null;
  if (!view && !userLabel) return <Typography.Text>{t("mail.labelNotFound")}</Typography.Text>;
  if (view && view.systemKey && !systemLabel) return <Typography.Text>{t("mail.labelNotFound")}</Typography.Text>;

  const title = folder ? folder.name : query ? t("search.resultsFor", { q: query }) : view ? t(view.i18nKey) : userLabel!.name;
  // Drafts open in the editor, everything else in the reading pane.
  const open = (id: string, latestMessageId: string, single: string | null = null) => {
    const show = () => setSearch((s) => { s.set("t", id); if (single) s.set("m", single); else s.delete("m"); return s; });
    if (view?.systemKey === "DRAFTS") {
      void composeApi.byMessage(latestMessageId).then((d) => openCompose({ draftId: d.id }), show);
      return;
    }
    show();
  };
  const close = () => setSearch((s) => { s.delete("t"); s.delete("m"); return s; });
  // Split panes only where there is room (≥ 1200 px); phones and the "none" setting show one at a time.
  const split = pane !== "none" && screens.xl === true;

  // Inbox tabs when more than Primary is enabled (PROMPT 6.6); each tab is the Inbox narrowed by category.
  const inboxTabs = view?.systemKey === "INBOX" && !query && tabs.length > 1;
  const filterBar = (
    // Outlook "Filter": one drop-down, so it fits a phone too.
    <Select className="bm-list-filter" size="small" variant="borderless" aria-label={t("mail.filter.label")} value={filter} popupMatchSelectWidth={false}
      suffixIcon={filter === "all" ? null : undefined}
      labelRender={({ label }) => <span title={t("mail.filter.label")}><FilterOutlined /> <span className={filter === "all" ? "bm-visually-hidden" : undefined}>{label}</span></span>}
      options={(Object.keys(filters) as (keyof typeof filters)[]).map((f) => ({ value: f, label: t(`mail.filter.${f}`) }))}
      onChange={(v: string) => setSearch((s) => { if (v === "all") s.delete("f"); else s.set("f", v); s.delete("t"); return s; })} />
  );
  const setJump = (day: string | null) => setSearch((s) => { if (day) s.set("j", day); else s.delete("j"); s.delete("t"); return s; });
  const jumpBar = sort === "date" && !asc && (
    <span className="bm-jump" title={t("mail.jump.label")}>
      <span className="bm-jump-field"><DatePicker size="small" format={dates.date} variant="borderless" allowClear={false} value={jumpDay && jump ? dayjs(jumpDay) : null} placeholder={t("mail.jump.label")}
        suffixIcon={<CalendarOutlined />} aria-label={t("mail.jump.label")} inputReadOnly={!screens.md} disabledDate={(d) => d.isAfter(dayjs(), "day")}
        onChange={(d) => setJump(d ? d.format("YYYY-MM-DD") : null)} /></span>
      {jump && <Tag closable onClose={() => setJump(null)}>{t("mail.jump.active", { date: new Intl.DateTimeFormat(fmt.locale, { timeZone: "UTC", dateStyle: "medium" }).format(new Date(jumpDay + "T12:00:00Z")) })}</Tag>}
    </span>
  );
  const list = (
    <ConversationList
      key={(scopeLabelId ?? "all") + query + (inboxTabs ? tab : "") + filter + (jump ?? "") + sort + asc}
      scope={{ labelId: view?.route === "all" ? null : scopeLabelId,
        q: bothQueries(query || (inboxTabs ? `category:${tab.toLowerCase()}` : ""), filterQuery) || undefined, sort, asc }}
      onSort={(s, a) => setSearch((p) => { if (s === "date" && !a) p.delete("s"); else p.set("s", `${s}-${a ? "asc" : "desc"}`); p.delete("t"); return p; })}
      systemKey={view?.systemKey ?? null}
      search={!!query}
      filters={<>{filterBar}{jumpBar}</>}
      saveSearch={query && !folder ? () => setSaving(true) : undefined}
      labels={all}
      title={title}
      openThreadId={threadId}
      openMessageId={messageId}
      onOpen={open}
      cards={split && pane === "right"}
    />
  );
  const listWithTabs = (
    <>
      {inboxTabs && <InboxTabs categories={tabs} active={tab} labels={all} onChange={(c) => setSearch((s) => { s.set("c", c); s.delete("t"); return s; })} />}
      {list}
    </>
  );
  const saveDialog = (
    <NewSearchFolder open={saving} initialQuery={query} onClose={() => setSaving(false)}
      onCreated={(f) => { setSaving(false); navigate(searchFolderPath(f.id)); }} />
  );
  const reader = threadId ? <ThreadView key={threadId + (messageId ?? "")} threadId={threadId} messageId={messageId} labels={all} systemKey={view?.systemKey ?? null} onClose={close} /> : null;

  return (
    <section aria-labelledby="mailbox-title" className={split ? `bm-split bm-split-${pane}${inboxTabs ? " bm-split-tabs" : ""}` : undefined}>
      {saveDialog}
      <Typography.Title level={4} id="mailbox-title" className={split ? (inboxTabs ? "bm-visually-hidden" : undefined) : threadId ? "bm-visually-hidden" : undefined}>{title}</Typography.Title>
      {split ? (
        <>
          <div className="bm-split-list">{listWithTabs}</div>
          <div className="bm-split-reader" ref={setReadingPane}>{reader ?? <div className="bm-nothing-open"><MailOutlined aria-hidden /><Typography.Text type="secondary">{t("mail.nothingSelected")}</Typography.Text></div>}</div>
        </>
      ) : (
        reader ?? listWithTabs
      )}
    </section>
  );
}
