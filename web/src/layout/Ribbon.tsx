import { useState, type ReactNode } from "react";
import { useSignOut } from "./useSignOut";
import { version } from "../../package.json";
import { useLocation, useNavigate } from "react-router-dom";
import { App, Button, Dropdown, Tooltip, Typography, type MenuProps } from "antd";
import {
  BgColorsOutlined, ClockCircleOutlined, DeleteOutlined, DownOutlined, EditOutlined, FlagFilled, FlagOutlined, FolderOpenOutlined,
  InboxOutlined, LayoutOutlined, MenuOutlined, MailOutlined, MenuFoldOutlined, PrinterOutlined, PushpinFilled, PushpinOutlined, QuestionCircleOutlined,
  ReadOutlined, RollbackOutlined, SettingOutlined, ShareAltOutlined, StopOutlined, TagOutlined, UnorderedListOutlined, UpOutlined,
  CarryOutOutlined, ColumnHeightOutlined, EyeOutlined, UsergroupAddOutlined, UserOutlined, SafetyOutlined, ImportOutlined, CoffeeOutlined,
  FilterOutlined, SignatureOutlined, ForwardOutlined, InfoCircleOutlined, LogoutOutlined, CommentOutlined, UndoOutlined,
} from "@ant-design/icons";
import { feedbackEvent } from "./FeedbackDialog";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { api, ApiError } from "../api/client";
import type { Labels } from "../api/types";
import { systemViews, userLabels } from "../modules/mail/labels";
import { mailKeys, type MailAction } from "../modules/mail/mailApi";
import { actUndoable, doneKeys, useDoneMessage, useUndoCommand } from "../modules/mail/undo";
import { SnoozeMenu } from "../modules/mail/SnoozeMenu";
import { helpEvent, sendCommand } from "../modules/mail/shortcuts";
import { useCompose } from "../modules/compose/composeStore";
import { useSaveSettings, useSettings, type MailSettings } from "../modules/settings/settingsApi";
import { currentTarget, useMailTargets } from "../store/mailTarget";
import { followUpDue, taskKeys, tasksApi, type FollowUp } from "../modules/tasks/tasksApi";
import { FollowUpCustom } from "../modules/tasks/FollowUpCustom";
import { useMe, useUserFormat } from "../session";
import { useUi, type Density, type ReadingPane, type ThemePreference } from "../store/ui";
import { useAsk } from "../useAsk";
import { useOwnMailbox } from "../store/mailbox";

type Tab = "file" | "home" | "view" | "help";

/** One ribbon command: a big icon over its label (classic) or icon and label on one line (simplified). */
function Cmd({ icon, label, onClick, disabled, menu, pressed, tone }: {
  /** Outlook colours some commands: archive green, junk amber, answers purple, the flag red. */
  tone?: "green" | "amber" | "purple" | "red" | "plain";
  icon: ReactNode; label: string; onClick?: () => void; disabled?: boolean; menu?: MenuProps; pressed?: boolean;
}) {
  const button = (
    <Button type="text" className="bm-rb-cmd" disabled={disabled} onClick={menu ? undefined : onClick} aria-pressed={pressed}
      aria-label={label} aria-haspopup={menu ? "menu" : undefined}>
      <span className={tone ? `bm-rb-icon bm-rb-${tone}` : "bm-rb-icon"} aria-hidden>{icon}</span>
      <span className="bm-rb-label">{label}{menu && <DownOutlined className="bm-rb-caret" />}</span>
    </Button>
  );
  return menu && !disabled ? <Dropdown trigger={["click"]} menu={menu}>{button}</Dropdown> : button;
}

function Group({ name, children }: { name: string; children: ReactNode }) {
  return (
    <div className="bm-rb-group" role="group" aria-label={name}>
      <div className="bm-rb-cmds">{children}</div>
      <div className="bm-rb-group-name" aria-hidden>{name}</div>
    </div>
  );
}

/**
 * The Outlook ribbon above mail: Home (commands on the checked or open conversations), View and Help, classic or
 * simplified. Commands act on the conversations checked in the list, else on the one open in the reading pane, and
 * are disabled when there is neither, as in Outlook.
 */
export function Ribbon({ onToggleFolders, onToggleMyDay, myDay }: { onToggleFolders: () => void; onToggleMyDay: () => void; myDay: boolean }) {
  const { t } = useTranslation();
  const me = useMe();
  const { message, modal } = App.useApp();
  const navigate = useNavigate();
  const location = useLocation();
  const qc = useQueryClient();
  const [tab, setTab] = useState<Tab>("home");
  const mode = useUi((s) => s.ribbon);
  const setMode = useUi((s) => s.setRibbon);
  const setReadingPane = useUi((s) => s.setReadingPane);
  const setDensity = useUi((s) => s.setDensity);
  const setTheme = useUi((s) => s.setTheme);
  const settings = useSettings();
  const save = useSaveSettings();
  const openCompose = useCompose((s) => s.open);
  const target = useMailTargets(currentTarget);
  const threadOpen = useMailTargets((s) => s.thread !== null);
  const labels = useQuery({ queryKey: mailKeys.labels, queryFn: () => api.get<Labels>("/api/v1/mail/labels") });

  // The list the user is in decides Delete (Trash: forever) and what Move takes the conversations out of.
  const route = location.pathname.replace(/^\/mail\//, "");
  const view = systemViews.find((v) => v.route === route);
  const fromLabelId = route.startsWith("label/") ? route.slice(6) : labels.data?.labels.find((l) => l.systemKey === view?.systemKey)?.id;
  const inTrash = view?.systemKey === "TRASH";
  const inSpam = view?.systemKey === "SPAM";
  const none = !target;

  const ask = useAsk();
  const leave = useSignOut();
  const sayDone = useDoneMessage();
  const { can: canUndo, undo } = useUndoCommand();
  const run = async (action: MailAction, opts: { labelId?: string; snoozeUntil?: Date; leaves?: boolean } = {}): Promise<boolean> => {
    if (!target) return false;
    if (action === "deleteForever" && !(await ask(t("mail.deleteForeverTitle"), t("mail.deleteForeverBody"), t("mail.deleteForever")))) return false;
    try {
      await actUndoable({ action, ...target.rows, labelId: opts.labelId, fromLabelId: action === "moveTo" ? fromLabelId : undefined,
        snoozeUntil: opts.snoozeUntil?.toISOString() });
      if (opts.leaves) target.leave();
      await qc.invalidateQueries({ queryKey: mailKeys.lists });
      await qc.invalidateQueries({ queryKey: mailKeys.labels });
      await qc.invalidateQueries({ queryKey: ["thread"] });
      if (action === "snooze") await qc.invalidateQueries({ queryKey: ["snoozed"] });
      const k = doneKeys[action];
      if (k) sayDone(t(k, { count: target.count }));
      return true;
    } catch (e) {
      message.error(e instanceof ApiError && e.title ? e.title : t("errors.actionFailed"));
      return false;
    }
  };

  const custom = labels.data ? userLabels(labels.data.labels) : [];
  const inbox = labels.data?.labels.find((l) => l.systemKey === "INBOX");
  const moveMenu: MenuProps = {
    items: [
      ...(inbox && view?.systemKey !== "INBOX" ? [{ key: inbox.id, icon: <InboxOutlined />, label: t("labels.inbox") }] : []),
      ...custom.map((l) => ({ key: l.id, label: l.name })),
      ...(custom.length === 0 && (!inbox || view?.systemKey === "INBOX") ? [{ key: "none", label: t("mail.noUserLabels"), disabled: true }] : []),
    ],
    onClick: ({ key }) => void run("moveTo", { labelId: key, leaves: true }),
  };
  const categorizeMenu: MenuProps = {
    items: custom.length === 0 ? [{ key: "none", label: t("mail.noUserLabels"), disabled: true }]
      : custom.map((l) => ({ key: l.id, label: <span><span className="bm-label-dot" style={l.colorBg ? { background: l.colorBg } : undefined} aria-hidden /> {l.name}</span> })),
    onClick: ({ key }) => void run("addLabel", { labelId: key }),
  };
  const reportMenu: MenuProps = {
    items: [
      { key: "spam", label: t("mail.reportSpam") },
      { key: "phishing", label: t("mail.reportPhishing"), danger: true },
      { type: "divider" },
      // Outlook Junk > "Junk E-mail Options…": safe and blocked senders.
      { key: "options", label: t("ribbon.junkOptions") },
    ],
    onClick: ({ key }) => key === "options" ? navigate("/settings/filters?tab=safe") : void run(key === "spam" ? "spam" : "reportPhishing", { leaves: true }),
  };

  const pane = (settings?.readingPane ?? "RIGHT").toLowerCase() as ReadingPane;
  const paneMenu: MenuProps = {
    selectable: true, selectedKeys: [pane],
    items: (["right", "below", "none"] as ReadingPane[]).map((p) => ({ key: p, label: t(`pane.${p}`) })),
    onClick: ({ key }) => { setReadingPane(key as ReadingPane); void save({ readingPane: key.toUpperCase() as MailSettings["readingPane"] }); },
  };
  const density = (settings?.density ?? "DEFAULT").toLowerCase() as Density;
  const densityMenu: MenuProps = {
    selectable: true, selectedKeys: [density],
    items: (["default", "comfortable", "compact"] as Density[]).map((d) => ({ key: d, label: t(`density.${d}`) })),
    onClick: ({ key }) => { setDensity(key as Density); void save({ density: key.toUpperCase() as MailSettings["density"] }); },
  };
  const conversationMenu: MenuProps = {
    selectable: true, selectedKeys: [settings?.conversationView === false ? "off" : "on"],
    items: [{ key: "on", label: t("ribbon.conversationsOn") }, { key: "off", label: t("ribbon.conversationsOff") }],
    onClick: ({ key }) => void save({ conversationView: key === "on" }),
  };
  const previewMenu: MenuProps = {
    selectable: true, multiple: true,
    selectedKeys: [...(settings?.previewText !== false ? ["text"] : []), ...(settings?.previewAttachments !== false ? ["attachments"] : [])],
    items: [{ key: "text", label: t("settings.previewText") }, { key: "attachments", label: t("settings.previewAttachments") }],
    onClick: ({ key }) => void save(key === "text" ? { previewText: settings?.previewText === false } : { previewAttachments: settings?.previewAttachments === false }),
  };
  const themeMenu: MenuProps = {
    selectable: true, selectedKeys: [(settings?.theme ?? "SYSTEM").toLowerCase()],
    items: (["system", "light", "dark"] as ThemePreference[]).map((m) => ({ key: m, label: t(`theme.${m}`) })),
    onClick: ({ key }) => { setTheme(key as ThemePreference); void save({ theme: key.toUpperCase() as MailSettings["theme"] }); },
  };
  // Outlook "Flag": flag now, or flag with a due date (a task in To Do linked to the message), or clear.
  const fmt = useUserFormat();
  const [customFollow, setCustomFollow] = useState(false);
  const own = useOwnMailbox();
  const followUp = (dueDate: string | null, reminderAt: string | null = null) => {
    if (!target) return;
    const messages = target.messageIds;
    void run("star").then(async (starred) => {
      if (!starred) return; // it said so; "done" beside it was wrong (BUG-674)
      await Promise.all(messages.map((messageId) =>
        tasksApi.create({ title: null, notes: null, dueDate, important: false, completed: false, messageId, reminderAt })));
      void qc.invalidateQueries({ queryKey: taskKeys.all });
      void message.success(t("mail.followUp.done"));
    }).catch(() => void message.error(t("errors.actionFailed")));
  };
  const flagMenu: MenuProps = {
    items: [
      // A date makes a task, and tasks are about mail of the person's own mailbox.
      ...(own ? [
        ...(["today", "tomorrow", "thisWeek", "nextWeek", "noDate"] as FollowUp[]).map((k) => ({ key: k, label: t(`mail.followUp.${k}`) })),
        { key: "custom", label: t("mail.followUp.custom") },
        { type: "divider" as const },
      ] : []),
      target?.starred ? { key: "clear", label: t("ribbon.unflag") } : { key: "flag", label: t("ribbon.flag") },
    ],
    onClick: ({ key }) => {
      if (!target) return;
      if (key === "flag" || key === "clear") { void run(key === "flag" ? "star" : "unstar"); return; }
      if (key === "custom") { setCustomFollow(true); return; }
      const today = new Intl.DateTimeFormat("en-CA", { timeZone: fmt.timeZone }).format(new Date());
      followUp(followUpDue(key as FollowUp, today));
    },
  };
  const ribbonMenu: MenuProps = {
    selectable: true, selectedKeys: [mode],
    items: [{ key: "classic", label: t("ribbon.classic") }, { key: "simplified", label: t("ribbon.simplified") }],
    onClick: ({ key }) => setMode(key as "classic" | "simplified"),
  };

  const home = (
    <>
      <Group name={t("ribbon.group.new")}>
        <Cmd icon={<EditOutlined />} label={t("ribbon.newMail")} onClick={() => openCompose({})} />
      </Group>
      <Group name={t("ribbon.group.delete")}>
        {inTrash || inSpam
          ? <Cmd tone="plain" icon={<DeleteOutlined />} label={t("mail.deleteForever")} disabled={none} onClick={() => void run("deleteForever", { leaves: true })} />
          : <Cmd tone="plain" icon={<DeleteOutlined />} label={t("ribbon.delete")} disabled={none} onClick={() => void run("trash", { leaves: true })} />}
        <Cmd tone="green" icon={<InboxOutlined />} label={t("mail.archive")} disabled={none || view?.systemKey !== "INBOX"} onClick={() => void run("archive", { leaves: true })} />
      </Group>
      <Group name={t("ribbon.group.report")}>
        {inSpam
          ? <Cmd tone="amber" icon={<StopOutlined />} label={t("mail.notSpam")} disabled={none} onClick={() => void run("notSpam", { leaves: true })} />
          : <Cmd tone="amber" icon={<StopOutlined />} label={t("ribbon.report")} disabled={none} menu={reportMenu} />}
      </Group>
      <Group name={t("ribbon.group.respond")}>
        <Cmd tone="purple" icon={<RollbackOutlined />} label={t("ribbon.reply")} disabled={!threadOpen} onClick={() => sendCommand("reply")} />
        <Cmd tone="purple" icon={<UsergroupAddOutlined />} label={t("ribbon.replyAll")} disabled={!threadOpen} onClick={() => sendCommand("replyAll")} />
        <Cmd tone="purple" icon={<ShareAltOutlined />} label={t("ribbon.forward")} disabled={!threadOpen} onClick={() => sendCommand("forward")} />
      </Group>
      <Group name={t("ribbon.group.move")}>
        <Cmd icon={<FolderOpenOutlined />} label={t("ribbon.move")} disabled={none} menu={moveMenu} />
      </Group>
      <Group name={t("ribbon.group.tags")}>
        {none
          ? <Cmd icon={<ReadOutlined />} label={t("mail.markAllRead")} disabled={threadOpen} onClick={() => sendCommand("markAllRead")} />
          : <Cmd tone="plain" icon={<MailOutlined />} label={target.unread ? t("ribbon.markRead") : t("ribbon.markUnread")}
              onClick={() => void run(target.unread ? "markRead" : "markUnread")} />}
        <Cmd tone="plain" icon={<TagOutlined />} label={t("ribbon.categorize")} disabled={none} menu={categorizeMenu} />
        <Cmd tone="red" icon={target?.starred ? <FlagFilled className="bm-flag-on" /> : <FlagOutlined />} label={t("ribbon.flag")}
          disabled={none} pressed={target?.starred} menu={flagMenu} />
        <Cmd tone="plain" icon={target?.pinned ? <PushpinFilled /> : <PushpinOutlined />} label={target?.pinned ? t("mail.unpin") : t("mail.pin")}
          disabled={none} pressed={target?.pinned} onClick={() => void run(target?.pinned ? "unpin" : "pin")} />
        {none
          ? <Cmd tone="plain" icon={<ClockCircleOutlined />} label={t("ribbon.snooze")} disabled />
          : <SnoozeMenu onSnooze={(until) => void run("snooze", { snoozeUntil: until, leaves: true })}
              trigger={<Button type="text" className="bm-rb-cmd" aria-label={t("ribbon.snooze")} aria-haspopup="menu">
                <span className="bm-rb-icon bm-rb-plain" aria-hidden><ClockCircleOutlined /></span>
                <span className="bm-rb-label">{t("ribbon.snooze")}<DownOutlined className="bm-rb-caret" /></span>
              </Button>} />}
      </Group>
      <Group name={t("ribbon.group.print")}>
        <Cmd tone="plain" icon={<PrinterOutlined />} label={t("mail.print")} disabled={!threadOpen} onClick={() => window.print()} />
      </Group>
      <Group name={t("ribbon.undo")}>
        <Cmd tone="plain" icon={<UndoOutlined />} label={t("ribbon.undo")} disabled={!canUndo} onClick={undo} />
      </Group>
    </>
  );

  const viewTab = (
    <>
      <Group name={t("ribbon.group.settings")}>
        <Cmd icon={<SettingOutlined />} label={t("ribbon.viewSettings")} onClick={() => navigate("/settings")} />
      </Group>
      <Group name={t("ribbon.group.messages")}>
        <Cmd icon={<UnorderedListOutlined />} label={t("ribbon.conversations")} menu={conversationMenu} />
        <Cmd icon={<EyeOutlined />} label={t("ribbon.messagePreview")} menu={previewMenu} />
      </Group>
      <Group name={t("ribbon.group.layout")}>
        <Cmd icon={<UpOutlined />} label={t("ribbon.ribbon")} menu={ribbonMenu} />
        <Cmd icon={<MenuFoldOutlined />} label={t("ribbon.folderPane")} onClick={onToggleFolders} />
        <Cmd icon={<LayoutOutlined />} label={t("ribbon.readingPane")} menu={paneMenu} />
        <Cmd icon={<CarryOutOutlined />} label={t("myDay.title")} pressed={myDay} onClick={onToggleMyDay} />
        <Cmd icon={<ColumnHeightOutlined />} label={t("density.title")} menu={densityMenu} />
        <Cmd icon={<BgColorsOutlined />} label={t("theme.title")} menu={themeMenu} />
      </Group>
    </>
  );

  const fileTab = (
    <>
      <Group name={t("ribbon.group.info")}>
        <Cmd icon={<UserOutlined />} label={t("settings.tabs.accounts")} onClick={() => navigate("/settings?tab=accounts")} />
        <Cmd icon={<SafetyOutlined />} label={t("nav.sessions")} onClick={() => navigate("/settings/sessions")} />
      </Group>
      <Group name={t("ribbon.group.openExport")}>
        <Cmd icon={<ImportOutlined />} label={t("settings.tabs.import")} onClick={() => navigate("/settings?tab=import")} />
      </Group>
      <Group name={t("ribbon.group.manage")}>
        <Cmd icon={<CoffeeOutlined />} label={t("nav.vacation")} onClick={() => navigate("/settings/vacation")} />
        <Cmd icon={<FilterOutlined />} label={t("nav.filters")} onClick={() => navigate("/settings/filters")} />
        <Cmd icon={<SignatureOutlined />} label={t("nav.signatures")} onClick={() => navigate("/settings/signatures")} />
        <Cmd icon={<ForwardOutlined />} label={t("nav.forwarding")} onClick={() => navigate("/settings/forwarding")} />
      </Group>
      <Group name={t("ribbon.group.print")}>
        <Cmd tone="plain" icon={<PrinterOutlined />} label={t("mail.print")} disabled={!threadOpen} onClick={() => window.print()} />
      </Group>
      <Group name={t("ribbon.group.options")}>
        <Cmd icon={<SettingOutlined />} label={t("ribbon.options")} onClick={() => navigate("/settings")} />
        <Cmd icon={<InfoCircleOutlined />} label={t("ribbon.about")} onClick={() => modal.info({
          title: t("ribbon.aboutTitle"),
          content: <Typography.Paragraph>{t("ribbon.aboutBody", { version })}</Typography.Paragraph>,
        })} />
        <Cmd icon={<LogoutOutlined />} label={t("nav.signOut")} onClick={() => void leave()} />
      </Group>
    </>
  );

  const helpTab = (
    <Group name={t("ribbon.group.help")}>
      <Cmd icon={<QuestionCircleOutlined />} label={t("shortcuts.title")} onClick={() => window.dispatchEvent(new Event(helpEvent))} />
      {me.feedback !== false && <Cmd icon={<CommentOutlined />} label={t("feedback.title")} onClick={() => window.dispatchEvent(new Event(feedbackEvent))} />}
    </Group>
  );

  return (
    <div className={`bm-ribbon bm-ribbon-${mode}`} role="region" aria-label={t("ribbon.title")}>
      <div className="bm-rb-tabs" role="tablist" aria-label={t("ribbon.title")}>
        <Button type="text" icon={<MenuOutlined />} onClick={onToggleFolders} aria-label={t("nav.toggleMenu")} className="bm-rb-menu" />
        {(["file", "home", "view", "help"] as Tab[]).map((k) => (
          <button key={k} type="button" role="tab" aria-selected={tab === k} className="bm-rb-tab" onClick={() => setTab(k)}>{t(`ribbon.tab.${k}`)}</button>
        ))}
        <span className="bm-header-spacer" />
        <Tooltip title={mode === "classic" ? t("ribbon.simplified") : t("ribbon.classic")}>
          <Button type="text" size="small" icon={mode === "classic" ? <UpOutlined /> : <DownOutlined />}
            aria-label={mode === "classic" ? t("ribbon.simplified") : t("ribbon.classic")} onClick={() => setMode(mode === "classic" ? "simplified" : "classic")} />
        </Tooltip>
      </div>
      <FollowUpCustom open={customFollow} onCancel={() => setCustomFollow(false)} onOk={(v) => { setCustomFollow(false); followUp(v.dueDate, v.reminderAt); }} />
      <div className="bm-rb-body" role="tabpanel">
        {tab === "file" ? fileTab : tab === "home" ? home : tab === "view" ? viewTab : helpTab}
      </div>
    </div>
  );
}
