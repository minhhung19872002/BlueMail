import { Suspense, useEffect, useMemo, useState, type DragEvent, type ReactNode } from "react";
import { Outlet, useLocation, useNavigate } from "react-router-dom";
import { Alert, App, Avatar, Button, Dropdown, FloatButton, Grid, Input, Layout, Menu, Modal, Progress, Spin, Tooltip, type MenuProps } from "antd";
import {
  BulbOutlined, CalendarOutlined, DownOutlined, RightOutlined, CarryOutOutlined, CheckSquareOutlined, CoffeeOutlined, DatabaseOutlined, ContactsOutlined, SettingOutlined, DeleteOutlined, EditOutlined, FilterOutlined, ForwardOutlined, LayoutOutlined, LogoutOutlined,
  MenuOutlined, PlusOutlined, InboxOutlined, ClockCircleOutlined, ExclamationCircleOutlined, SendOutlined, FileTextOutlined, FieldTimeOutlined,
  FolderOutlined, FileSearchOutlined, StopOutlined, SafetyOutlined, SignatureFilled, TeamOutlined, UndoOutlined, UserOutlined, StarOutlined, StarFilled, MailOutlined,
  CommentOutlined,
} from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { api } from "../api/client";
import { failureText } from "../api/failure";
import type { Labels } from "../api/types";
import { useSignOut } from "./useSignOut";
import { FeedbackDialog, feedbackEvent } from "./FeedbackDialog";
import { bytes, number } from "../format";
import { countFor, labelPalette, systemViews, userLabels } from "../modules/mail/labels";
import { createLabel, deleteLabel, mailKeys, type MailAction, type Rows } from "../modules/mail/mailApi";
import { dragType } from "../modules/mail/ConversationList";
import { useMailboxLive } from "../modules/mail/realtime";
import { SearchBox } from "../modules/mail/SearchBox";
import { NewSearchFolder, searchFolderPath, useSearchFolderCounts } from "../modules/mail/SearchFolders";
import { ShortcutHost } from "../modules/mail/ShortcutHost";
import { actUndoable, doneKeys, dropAction, UndoHost } from "../modules/mail/undo";
import { rulesApi, rulesKeys, vacationActive } from "../modules/settings/rulesApi";
import { useSaveSettings, useSettings, withChange, type MailSettings } from "../modules/settings/settingsApi";
import { ComposeDock } from "../modules/compose/ComposeDock";
import { CalendarReminders } from "../modules/calendar/CalendarReminders";
import { MailboxSwitcher } from "./MailboxSwitcher";
import { PartBoundary } from "./PartBoundary";
import { MyDay } from "./MyDay";
import { Ribbon } from "./Ribbon";
import { useCompose } from "../modules/compose/composeStore";
import { parseMailto, textToHtml } from "../modules/compose/compose";
import { emptyDraft } from "../modules/compose/composeApi";
import { useMe } from "../session";
import { isHeading, useFolded, type Heading } from "./foldedHeadings";
import { BrandMark } from "./BrandMark";
import { OrgMessages } from "./OrgMessages";
import { SurveyBar } from "./SurveyBar";
import { OrgAppsButton, TileIcon, useOrgApps } from "./OrgApps";
import { OfflineBar } from "../offline/OfflineBar";
import { useAdminSections } from "../modules/admin/adminSections";
import { useUi, type Density, type ReadingPane, type ThemePreference } from "../store/ui";
import { useOnce } from "../useOnce";
import { focusField } from "../dialogFocus";

const { Header, Sider, Content } = Layout;

// System lists that accept dropped conversations ("move to").
/** What is said after a drop, where the row in the list may show no change. */
const droppedKeys: Partial<Record<MailAction, string>> = { addLabel: "mail.done.labelled", star: "mail.done.starred", important: "mail.done.important" };
const dropTargets = new Set(["INBOX", "SPAM", "TRASH", "IMPORTANT", "STARRED"]);

// Folder icons as in Outlook's folder pane.
const viewIcons: Record<string, ReactNode> = {
  inbox: <InboxOutlined />, starred: <StarOutlined />, snoozed: <ClockCircleOutlined />, important: <ExclamationCircleOutlined />,
  sent: <SendOutlined />, drafts: <FileTextOutlined />, scheduled: <FieldTimeOutlined />, all: <FolderOutlined />, spam: <StopOutlined />,
  trash: <DeleteOutlined />,
};

export function AppShell() {
  const { t } = useTranslation();
  const me = useMe();
  const navigate = useNavigate();
  const location = useLocation();
  const screens = Grid.useBreakpoint();
  // Outlook "My Day": today's calendar and the to-do list in a pane beside mail.
  const [myDay, setMyDay] = useState(false);
  const { message, modal } = App.useApp();
  const qc = useQueryClient();
  // Phones (< md): the label column is an overlay, closed by default; desktop keeps the stored preference.
  const narrow = screens.md === false;
  const [mobileOpen, setMobileOpen] = useState(false);
  const storedCollapsed = useUi((s) => s.sidebarCollapsed);
  const toggleStored = useUi((s) => s.toggleSidebar);
  // Tablets (md..lg): the label column is a rail of icons; opened, it floats over the list instead of squeezing it.
  const tablet = !narrow && screens.lg === false;
  const collapsed = narrow || tablet ? !mobileOpen : storedCollapsed;
  const toggle = narrow || tablet ? () => setMobileOpen((o) => !o) : toggleStored;
  const setTheme = useUi((s) => s.setTheme);
  const setDensity = useUi((s) => s.setDensity);
  const setReadingPane = useUi((s) => s.setReadingPane);
  const setUndoSeconds = useUi((s) => s.setUndoSeconds);
  const openCompose = useCompose((s) => s.open);
  const writing = useCompose((s) => s.windows.some((w) => !w.minimized)); // a message fills a phone's screen: nothing floats over it
  // A mailto: link (from a message, or the browser's mail handler) arrives as ?mailto=: open it in a compose window once.
  useEffect(() => {
    const params = new URLSearchParams(location.search);
    const uri = params.get("mailto");
    if (uri === null) return;
    params.delete("mailto");
    navigate({ pathname: location.pathname, search: params.toString() ? `?${params}` : "" }, { replace: true });
    const m = parseMailto(uri);
    if (m) openCompose({ initial: { ...emptyDraft(), to: m.to, cc: m.cc, bcc: m.bcc, subject: m.subject, html: textToHtml(m.body) } });
  }, [location.search, location.pathname, navigate, openCompose]);
  const adminSections = useAdminSections();
  const canAdmin = adminSections.length > 0;
  const labels = useQuery({ queryKey: mailKeys.labels, queryFn: () => api.get<Labels>("/api/v1/mail/labels") });
  const vacation = useQuery({ queryKey: rulesKeys.vacation, queryFn: rulesApi.vacation });
  const settings = useSettings();
  const saveSettings = useSaveSettings();
  const leave = useSignOut();
  const [newLabel, setNewLabel] = useState<string | null>(null);
  const [newColor, setNewColor] = useState<string | null>(null);
  const [newFolder, setNewFolder] = useState(false);
  const folded = useFolded((s) => s.folded);
  const searchFolders = useMemo(() => settings?.searchFolders ?? [], [settings?.searchFolders]);
  const folderCounts = useSearchFolderCounts(searchFolders);
  const orgApps = useOrgApps();
  useMailboxLive();

  const inboxUnread = labels.data ? countFor(systemViews[0]!, labels.data.labels) : 0;
  useEffect(() => {
    document.title = inboxUnread > 0 ? t("app.titleUnread", { count: inboxUnread }) : t("app.title");
  }, [inboxUnread, t]);

  const navItems: MenuProps["items"] = useMemo(() => {
    const refresh = async () => {
      await qc.invalidateQueries({ queryKey: mailKeys.lists });
      await qc.invalidateQueries({ queryKey: mailKeys.labels });
      await qc.invalidateQueries({ queryKey: ["thread"] });
    };

    // Drop conversations dragged from the list: onto a system list what its own command does (a star, Trash, not junk…), onto a
    // user label "add label".
    const drop = (labelId: string, systemKey?: string | null) => ({
      onDragOver: (e: DragEvent) => {
        if (e.dataTransfer.types.includes(dragType)) e.preventDefault();
      },
      onDrop: (e: DragEvent) => {
        const raw = e.dataTransfer.getData(dragType);
        if (!raw) return;
        e.preventDefault();
        const rows = JSON.parse(raw) as Rows & { fromLabelId?: string };
        const action = dropAction(systemKey, labels.data?.labels.find((l) => l.id === rows.fromLabelId)?.systemKey);
        void actUndoable({ action, threadIds: rows.threadIds, messageIds: rows.messageIds, labelId: action === "addLabel" ? labelId : undefined, fromLabelId: rows.fromLabelId })
          .then(refresh)
          .then(() => void message.success(t(droppedKeys[action] ?? doneKeys[action] ?? "mail.done.moved", { count: (rows.messageIds ?? rows.threadIds ?? []).length })));
      },
    });

    const confirmDelete = (id: string, name: string) =>
      modal.confirm({
        title: t("mail.deleteLabelTitle", { name }),
        content: t("mail.deleteLabelBody"),
        okButtonProps: { danger: true },
        onOk: async () => {
          await deleteLabel(id);
          await refresh();
          if (location.pathname === `/mail/label/${id}`) navigate("/mail/inbox");
        },
      });

    const confirmDeleteFolder = (id: string, name: string) =>
      modal.confirm({
        title: t("mail.searchFolders.delete", { name }),
        content: t("mail.searchFolders.deleteBody"),
        okButtonProps: { danger: true },
        onOk: async () => {
          const path = searchFolderPath(id);
          await saveSettings((now) => ({ searchFolders: now.searchFolders.filter((f) => f.id !== id), favorites: now.favorites.filter((x) => x !== path) }));
          if (location.pathname === path) navigate("/mail/inbox");
        },
      });

    // Favorites (Outlook on the web): pinned lists at the top of the folder pane; a star on every list toggles it.
    const favorites = settings?.favorites ?? [];
    const toggleFavorite = (key: string) => {
      const was = favorites.includes(key);
      void saveSettings((now) => ({ favorites: withChange(now.favorites, was ? [key] : [], was ? [] : [key]) }));
    };
    const favButton = (key: string, name: string) => (
      <Button size="small" type="text" className="bm-nav-fav" aria-pressed={favorites.includes(key)}
        icon={favorites.includes(key) ? <StarFilled /> : <StarOutlined />}
        aria-label={t(favorites.includes(key) ? "mail.fav.remove" : "mail.fav.add") + ": " + name}
        onClick={(e) => { e.stopPropagation(); toggleFavorite(key); }} />
    );
    const favItems: NonNullable<MenuProps["items"]> = [];
    for (const key of favorites) {
      const v = systemViews.find((x) => `/mail/${x.route}` === key);
      const l = key.startsWith("/mail/label/") ? labels.data?.labels.find((x) => `/mail/label/${x.id}` === key) : undefined;
      const sf = key.startsWith("/mail/folder/") ? searchFolders.find((x) => searchFolderPath(x.id) === key) : undefined;
      if (sf) {
        const n = folderCounts[sf.id] ?? 0;
        favItems.push({
          key: "fav:" + key,
          icon: <FileSearchOutlined />,
          label: (
            <span className="bm-nav-item">
              <span className="bm-nav-label">{sf.name}</span>
              {n > 0 && <span className="bm-nav-count">{number(n, me.locale)}</span>}
              {favButton(key, sf.name)}
            </span>
          ),
        });
        continue;
      }
      if (!v && !l) continue;
      const name = v ? t(v.i18nKey) : l!.name;
      const n = v ? (labels.data ? countFor(v, labels.data.labels) : 0) : l!.unread;
      favItems.push({
        key: "fav:" + key,
        icon: v ? viewIcons[v.route] : <span className="bm-label-dot" style={l!.colorBg ? { background: l!.colorBg } : undefined} aria-hidden />,
        label: (
          <span className="bm-nav-item">
            <span className="bm-nav-label">{name}</span>
            {n > 0 && <span className="bm-nav-count">{number(n, me.locale)}</span>}
            {favButton(key, name)}
          </span>
        ),
      });
    }

    // Outlook: an arrow before the heading; the heading opens and closes what is under it.
    const fold = (key: Heading, name: string) => (
      <span className="bm-nav-fold" role="button" aria-expanded={!folded.includes(key)}>
        {folded.includes(key) ? <RightOutlined className="bm-flip-rtl" aria-hidden /> : <DownOutlined aria-hidden />}<span>{name}</span>
      </span>
    );
    const items: NonNullable<MenuProps["items"]> = systemViews.map((v) => {
      const n = labels.data ? countFor(v, labels.data.labels) : 0;
      const target = v.systemKey ? labels.data?.labels.find((l) => l.systemKey === v.systemKey) : undefined;
      return {
        key: `/mail/${v.route}`,
        icon: viewIcons[v.route],
        label: (
          <span className="bm-nav-item" {...(target && dropTargets.has(v.systemKey ?? "") ? drop(target.id, v.systemKey) : {})}>
            <span>{t(v.i18nKey)}</span>
            {n > 0 && <span className="bm-nav-count" aria-label={t("labels.unreadCount", { count: n })}>{number(n, me.locale)}</span>}
            {favButton(`/mail/${v.route}`, t(v.i18nKey))}
          </span>
        ),
      };
    });
    const custom = labels.data ? userLabels(labels.data.labels) : [];
    items.push({ type: "divider" });
    // Not "disabled": that would also disable the + button inside; a click on the heading itself folds it.
    items.push({
      key: "labels-head",
      className: "bm-nav-heading",
      label: (
        <span className="bm-nav-item">
          {fold("labels-head", t("nav.labelsHeading"))}
          <Button size="small" type="text" className="bm-nav-add" icon={<PlusOutlined />} aria-label={t("mail.newLabel")}
            onClick={(e) => { e.stopPropagation(); setNewLabel(""); }} />
        </span>
      ),
    });
    if (!folded.includes("labels-head")) items.push(...custom.map((l) => ({
      key: `/mail/label/${l.id}`,
      label: (
        <span className="bm-nav-item" {...drop(l.id)}>
          <span className="bm-label-dot" style={l.colorBg ? { background: l.colorBg } : undefined} aria-hidden />
          <span className="bm-nav-label">{l.name}</span>
          {l.unread > 0 && <span className="bm-nav-count">{number(l.unread, me.locale)}</span>}
          {favButton(`/mail/label/${l.id}`, l.name)}
          <Button size="small" type="text" className="bm-nav-del" icon={<DeleteOutlined />} aria-label={t("mail.deleteLabelTitle", { name: l.name })}
            onClick={(e) => { e.stopPropagation(); confirmDelete(l.id, l.name); }} />
        </span>
      ),
    })));
    // Outlook "Search Folders": saved searches with their unread count.
    items.push({ type: "divider" });
    items.push({
      key: "folders-head",
      className: "bm-nav-heading",
      label: (
        <span className="bm-nav-item">
          {fold("folders-head", t("mail.searchFolders.heading"))}
          <Button size="small" type="text" className="bm-nav-add" icon={<PlusOutlined />} aria-label={t("mail.searchFolders.new")}
            onClick={(e) => { e.stopPropagation(); setNewFolder(true); }} />
        </span>
      ),
    });
    if (!folded.includes("folders-head")) items.push(...searchFolders.map((f) => {
      const n = folderCounts[f.id] ?? 0;
      return {
        key: searchFolderPath(f.id),
        icon: <FileSearchOutlined />,
        label: (
          <span className="bm-nav-item" title={f.query}>
            <span className="bm-nav-label">{f.name}</span>
            {n > 0 && <span className="bm-nav-count" aria-label={t("labels.unreadCount", { count: n })}>{number(n, me.locale)}</span>}
            {favButton(searchFolderPath(f.id), f.name)}
            <Button size="small" type="text" className="bm-nav-del" icon={<DeleteOutlined />} aria-label={t("mail.searchFolders.delete", { name: f.name })}
              onClick={(e) => { e.stopPropagation(); confirmDeleteFolder(f.id, f.name); }} />
          </span>
        ),
      };
    }));
    if (narrow) {
      // Phones have no app rail: the other apps are reached from the menu.
      items.unshift(
        { key: "/calendar", icon: <CalendarOutlined />, label: t("nav.calendar") },
        { key: "/contacts", icon: <ContactsOutlined />, label: t("nav.contacts") },
        { key: "/tasks", icon: <CheckSquareOutlined />, label: t("nav.tasks") },
        // The organisation's own apps (P-MAIL-18): links to other sites, opened in a new tab.
        ...(orgApps.length > 0 ? [{
          type: "group" as const, key: "org-apps", label: t("nav.orgApps"),
          children: orgApps.map((a) => ({
            key: `tile:${a.id}`, icon: <TileIcon tile={a} />,
            label: <a href={a.url} target="_blank" rel="noopener noreferrer" title={a.description ?? undefined}>{a.name}</a>,
          })),
        }] : []),
        { type: "divider" },
      );
    }
    if (favItems.length > 0) {
      items.unshift(
        { key: "fav-head", className: "bm-nav-heading", label: <span className="bm-nav-item">{fold("fav-head", t("mail.fav.heading"))}</span> },
        ...(folded.includes("fav-head") ? [] : favItems),
        { type: "divider" },
      );
    }
    if (canAdmin) {
      items.push({ type: "divider" });
      items.push({ key: `/admin/${adminSections[0]?.key ?? ""}`, icon: <TeamOutlined />, label: t("nav.admin") });
    }
    return items;
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [labels.data, canAdmin, adminSections, t, qc, message, modal, location.pathname, navigate, settings?.favorites, narrow, searchFolders, folderCounts, orgApps, folded]);

  const [savingLabel, saveOnce] = useOnce();
  const saveLabel = () => saveOnce(async () => {
    const name = newLabel?.trim();
    if (!name) return;
    try {
      await createLabel(name, newColor, null);
      setNewLabel(null);
      setNewColor(null);
      await qc.invalidateQueries({ queryKey: mailKeys.labels });
    } catch (e) {
      message.error(failureText(e, t));
    }
  });

  const accountMenu: MenuProps = {
    items: [
      { key: "who", label: me.email, disabled: true },
      { type: "divider" },
      { key: "/settings", icon: <SettingOutlined />, label: t("nav.settings") },
      { key: "/contacts", icon: <ContactsOutlined />, label: t("nav.contacts") },
      { key: "/settings/sessions", icon: <SafetyOutlined />, label: t("nav.sessions") },
      { key: "/settings/signatures", icon: <SignatureFilled />, label: t("nav.signatures") },
      { key: "/settings/filters", icon: <FilterOutlined />, label: t("nav.filters") },
      { key: "/settings/vacation", icon: <CoffeeOutlined />, label: t("nav.vacation") },
      { key: "/settings/forwarding", icon: <ForwardOutlined />, label: t("nav.forwarding") },
      { key: "/settings/storage", icon: <DatabaseOutlined />, label: t("nav.storage") },
      {
        key: "undo", icon: <UndoOutlined />, label: t("compose.undoSetting"),
        children: [5, 10, 20, 30].map((n) => ({ key: `undo:${n}`, label: t("compose.undoSeconds", { n }) })),
      },
      {
        key: "theme", icon: <BulbOutlined />, label: t("theme.title"),
        children: (["system", "light", "dark"] as ThemePreference[]).map((m) => ({ key: `theme:${m}`, label: t(`theme.${m}`) })),
      },
      {
        key: "pane", icon: <LayoutOutlined />, label: t("pane.title"),
        children: (["none", "right", "below"] as ReadingPane[]).map((p) => ({ key: `pane:${p}`, label: t(`pane.${p}`) })),
      },
      {
        key: "density", label: t("density.title"),
        children: (["default", "comfortable", "compact"] as Density[]).map((d) => ({ key: `density:${d}`, label: t(`density.${d}`) })),
      },
      { key: "notify", label: t("mail.enableNotifications"), disabled: !("Notification" in window) || Notification.permission !== "default" },
      ...(me.feedback !== false ? [{ key: "feedback", icon: <CommentOutlined />, label: t("feedback.title") }] : []),
      { type: "divider" },
      { key: "signout", icon: <LogoutOutlined />, label: t("nav.signOut") },
    ],
    onClick: ({ key }) => {
      if (key === "signout") void leave();
      else if (key === "notify") void Notification.requestPermission();
      else if (key === "feedback") window.dispatchEvent(new Event(feedbackEvent));
      // Quick switches change the account settings (server), which every device follows.
      else if (key.startsWith("theme:")) { setTheme(key.slice(6) as ThemePreference); void saveSettings({ theme: key.slice(6).toUpperCase() as MailSettings["theme"] }); }
      else if (key.startsWith("density:")) { setDensity(key.slice(8) as Density); void saveSettings({ density: key.slice(8).toUpperCase() as MailSettings["density"] }); }
      else if (key.startsWith("pane:")) { setReadingPane(key.slice(5) as ReadingPane); void saveSettings({ readingPane: key.slice(5).toUpperCase() as MailSettings["readingPane"] }); }
      else if (key.startsWith("undo:")) {
        const n = Number(key.slice(5)) as 5 | 10 | 20 | 30;
        setUndoSeconds(n);
        void saveSettings({ undoSendSeconds: n });
      }
      else if (key.startsWith("/")) navigate(key);
    },
  };

  // Outlook: the ribbon over mail on wide screens (phones keep the list's own bars).
  const showRibbon = !narrow && location.pathname.startsWith("/mail");
  // Outlook's Calendar, People and To Do have no mail folders beside them; a phone's menu is also the way to the other apps.
  const hasFolders = narrow || !/^\/(calendar|tasks|contacts)(\/|$)/.test(location.pathname);
  const quota = labels.data?.quotaBytes ?? 0;
  const used = labels.data?.usedBytes ?? 0;

  return (
    <Layout className={showRibbon ? "bm-shell bm-has-ribbon" : "bm-shell"}>
      <Header className="bm-header">
        {!showRibbon && hasFolders && <Button type="text" icon={<MenuOutlined />} onClick={toggle} aria-label={t("nav.toggleMenu")} aria-expanded={!collapsed} />}
        <span className="bm-brand"><BrandMark branding={me.branding} />{me.tenantName}</span>
        <div className="bm-header-search"><SearchBox /></div>
        <Tooltip title={t("myDay.title")}>
          <Button type="text" icon={<CarryOutOutlined />} aria-label={t("myDay.title")} aria-pressed={myDay} onClick={() => setMyDay((v) => !v)} />
        </Tooltip>
        <MyDay open={myDay} onClose={() => setMyDay(false)} />
        {me.feedback !== false && <FeedbackDialog pathname={location.pathname} />}
        <Dropdown menu={accountMenu} trigger={["click"]}>
          <Button type="text" aria-label={narrow ? t("nav.account") : `${me.displayName} · ${t("nav.account")}`}>
            <Avatar size="small" icon={<UserOutlined />} />
            {!narrow && <span>{me.displayName}</span>}
          </Button>
        </Dropdown>
      </Header>
      <Layout hasSider>
        {!narrow && (
          // App switcher of Outlook on the web: one column of apps at the window edge.
          <nav className="bm-app-rail" aria-label={t("nav.apps")}>
            <Tooltip title={t("nav.mail")} placement="right">
              <Button type="text" icon={<MailOutlined />} aria-label={t("nav.mail")} aria-current={location.pathname.startsWith("/mail") ? "page" : undefined}
                onClick={() => navigate("/mail/inbox")} />
            </Tooltip>
            <Tooltip title={t("nav.calendar")} placement="right">
              <Button type="text" icon={<CalendarOutlined />} aria-label={t("nav.calendar")} aria-current={location.pathname.startsWith("/calendar") ? "page" : undefined}
                onClick={() => navigate("/calendar")} />
            </Tooltip>
            <Tooltip title={t("nav.contacts")} placement="right">
              <Button type="text" icon={<ContactsOutlined />} aria-label={t("nav.contacts")} aria-current={location.pathname.startsWith("/contacts") ? "page" : undefined}
                onClick={() => navigate("/contacts")} />
            </Tooltip>
            <Tooltip title={t("nav.tasks")} placement="right">
              <Button type="text" icon={<CheckSquareOutlined />} aria-label={t("nav.tasks")} aria-current={location.pathname.startsWith("/tasks") ? "page" : undefined}
                onClick={() => navigate("/tasks")} />
            </Tooltip>
            <OrgAppsButton />
          </nav>
        )}
        <Layout className="bm-work">
        {showRibbon && <Ribbon onToggleFolders={toggle} onToggleMyDay={() => setMyDay((v) => !v)} myDay={myDay} />}
        <Layout hasSider className="bm-work-main">
        {hasFolders && <Sider
          className={narrow ? "bm-sider bm-sider-overlay" : tablet ? "bm-sider bm-sider-float" : "bm-sider"}
          width={256}
          collapsedWidth={narrow ? 0 : 72}
          collapsed={collapsed}
          trigger={null}
          theme="light"
        >
          {!showRibbon && <div className="bm-compose-btn-wrap">
            <Button type="primary" size="large" icon={<EditOutlined />} className="bm-compose-btn" onClick={() => openCompose({})}
              aria-label={t("compose.compose")}>
              {!collapsed && t("compose.compose")}
            </Button>
          </div>}
          <MailboxSwitcher collapsed={collapsed} />
          <nav aria-label={t("nav.labels")}>
            <Menu
              mode="inline"
              selectedKeys={location.pathname.startsWith("/admin/") && adminSections[0] ? [`/admin/${adminSections[0].key}`] : [location.pathname, "fav:" + location.pathname]}
              items={navItems}
              onClick={({ key }) => {
                if (isHeading(key)) { useFolded.getState().toggle(key); return; }
                if (key.startsWith("tile:")) return;
                navigate(key.startsWith("fav:") ? key.slice(4) : key);
                if ((narrow || tablet) && !collapsed) toggle();
              }}
            />
          </nav>
          {!collapsed && quota > 0 && (
            <div className="bm-storage">
              <Tooltip title={t("storage.tooltip")}>
                <Progress percent={Math.min(100, Math.round((used / quota) * 100))} showInfo={false} size="small" aria-label={t("storage.tooltip")} />
              </Tooltip>
              {t("storage.used", { used: bytes(used, me.locale), quota: bytes(quota, me.locale) })}
            </div>
          )}
        </Sider>}
        <NewSearchFolder open={newFolder} onClose={() => setNewFolder(false)}
          onCreated={(f) => { setNewFolder(false); navigate(searchFolderPath(f.id)); }} />
        <Modal open={newLabel !== null} title={t("mail.newLabel")} okText={t("mail.create")} confirmLoading={savingLabel} onOk={() => void saveLabel()}
          onCancel={() => setNewLabel(null)} afterOpenChange={focusField} okButtonProps={{ disabled: !newLabel?.trim() }}>
          <Input maxLength={225} value={newLabel ?? ""} onChange={(e) => setNewLabel(e.target.value)} onPressEnter={() => void saveLabel()}
            aria-label={t("mail.labelName")} placeholder={t("mail.labelName")} />
          <div className="bm-palette" role="radiogroup" aria-label={t("mail.labelColor")}>
            {labelPalette.map((c, i) => (
              <button key={c} type="button" role="radio" aria-checked={newColor === c} aria-label={t("mail.colorN", { n: i + 1 })}
                className="bm-swatch" style={{ background: c }} onClick={() => setNewColor(newColor === c ? null : c)} />
            ))}
          </div>
        </Modal>
        <Content className="bm-content">
          <OfflineBar />
          <OrgMessages />
          <SurveyBar />
          {vacationActive(vacation.data) && (
            // "While it is on there is a reminder at the top of the page" (PROMPT 6.8)
            <Alert className="bm-banner bm-vacation-banner" type="info" showIcon message={t("vacation.banner")} action={
              <Button size="small" onClick={() => void rulesApi.vacation().then((now) => rulesApi.saveVacation({ ...now, enabled: false }))
                .then(() => qc.invalidateQueries({ queryKey: rulesKeys.vacation }))}>{t("vacation.turnOff")}</Button>
            } />
          )}
          <div className="bm-panel">
            <PartBoundary at={location.pathname}><Suspense fallback={<Spin fullscreen />}><Outlet /></Suspense></PartBoundary>
          </div>
        </Content>
        </Layout>
        </Layout>
        {narrow && !writing && location.pathname.startsWith("/mail") && (
        // Phones: the folder pane (with its Compose button) is closed, so Compose floats like in Outlook mobile.
        <FloatButton type="primary" icon={<EditOutlined />} aria-label={t("compose.compose")} tooltip={t("compose.compose")}
          className="bm-compose-fab" onClick={() => openCompose({})} />
      )}
      <CalendarReminders />
      <PartBoundary><ComposeDock /></PartBoundary>
        <ShortcutHost enabled={settings?.keyboardShortcuts ?? false} />
        <UndoHost enabled={location.pathname.startsWith("/mail")} />
      </Layout>
    </Layout>
  );
}
