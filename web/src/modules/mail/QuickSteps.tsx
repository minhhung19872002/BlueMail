import { useState } from "react";
import { App, Button, Dropdown, Input, Modal, Select, Space, Tooltip, Typography } from "antd";
import { DeleteOutlined, PlusOutlined, ThunderboltOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import type { LabelSummary } from "../../api/types";
import { useSaveSettings, useSettings, type QuickStep, type QuickStepAction } from "../settings/settingsApi";
import { ownLabels } from "../settings/rulesApi";
import { act, mailKeys, type MailAction, type Rows } from "./mailApi";
import { forgetUndo } from "./undo";

/** Actions a Quick Step may contain (the server keeps the same list: reversible actions only). */
export const quickStepActions = [
  "markRead", "markUnread", "star", "unstar", "important", "notImportant", "archive", "moveToInbox", "trash", "addLabel", "removeLabel", "moveTo", "mute",
] as const;
const needsLabel = (a: string) => a === "addLabel" || a === "removeLabel" || a === "moveTo";
export const MaxSteps = 20;
export const MaxActions = 5;

/** True when running the step takes the conversation out of the list being read (so the reading pane closes). */
export function leavesList(step: QuickStep): boolean {
  return step.actions.some((a) => a.action === "archive" || a.action === "trash" || a.action === "moveTo");
}

/**
 * Whether every label the step names is there: it may be deleted since, or belong to another mailbox than the open one. Such a step ran
 * as far as that label: the conversation was archived, say, and then there was no label to find it by (BUG-684).
 */
export function canRun(step: QuickStep, labels: LabelSummary[]): boolean {
  return step.actions.every((a) => !needsLabel(a.action) || labels.some((l) => l.id === a.labelId));
}

/** Runs the actions in order on the conversations; stops at the first failure. */
export async function runQuickStep(step: QuickStep, rows: Rows): Promise<void> {
  // Several actions are not one that Undo can take back, and what was done before them is no longer the last thing done.
  forgetUndo();
  for (const a of step.actions) {
    await act({ action: a.action as MailAction, ...rows, labelId: a.labelId ?? undefined });
  }
}

/** Outlook "Quick Steps": the thread toolbar menu, with "Manage" to edit the steps. */
export function QuickStepsMenu({ rows, labels, onLeft }: { rows: Rows; labels: LabelSummary[]; onLeft: () => void }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const settings = useSettings();
  const [managing, setManaging] = useState(false);
  const steps = settings?.quickSteps ?? [];

  const run = async (step: QuickStep) => {
    try {
      await runQuickStep(step, rows);
      await qc.invalidateQueries({ queryKey: mailKeys.lists });
      await qc.invalidateQueries({ queryKey: mailKeys.labels });
      message.success(t("quickSteps.done", { name: step.name }));
      if (leavesList(step)) onLeft();
      else await qc.invalidateQueries({ queryKey: ["thread"] });
    } catch {
      message.error(t("errors.actionFailed"));
      // The actions before the one that failed were done (BUG-657).
      for (const queryKey of [mailKeys.lists, mailKeys.labels, ["thread"]]) void qc.invalidateQueries({ queryKey });
    }
  };

  return (
    <>
      <Dropdown trigger={["click"]} menu={{
        items: [
          ...steps.map((s) => (canRun(s, labels) ? { key: s.id, label: s.name }
            : { key: s.id, label: s.name, disabled: true, title: t("quickSteps.labelMissing") })),
          ...(steps.length > 0 ? [{ type: "divider" as const }] : []),
          { key: "__manage", label: t("quickSteps.manage") },
        ],
        onClick: ({ key }) => {
          if (key === "__manage") setManaging(true);
          else if (steps.find((s) => s.id === key)) void run(steps.find((s) => s.id === key)!);
        },
      }}>
        <Tooltip title={t("quickSteps.title")}><Button type="text" icon={<ThunderboltOutlined />} aria-label={t("quickSteps.title")} /></Tooltip>
      </Dropdown>
      {managing && <QuickStepsEditor steps={steps} onClose={() => setManaging(false)} />}
    </>
  );
}

function QuickStepsEditor({ steps, onClose }: { steps: QuickStep[]; onClose: () => void }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const save = useSaveSettings();
  const [draft, setDraft] = useState<QuickStep[]>(() => steps.map((s) => ({ ...s, actions: s.actions.map((a) => ({ ...a })) })));
  const [opened] = useState(() => new Set(steps.map((s) => s.id)));
  const [busy, setBusy] = useState(false);
  // Quick steps are the person's, for the own mailbox's labels: with those of an open shared mailbox they worked nowhere else.
  const labels = useQuery(ownLabels);
  const userLabels = (labels.data?.labels ?? []).filter((l) => l.systemKey === null);
  // A label that is gone shows as not chosen, not as its number.
  const chosen = (id: string | null) => (id && (!labels.data || userLabels.some((l) => l.id === id)) ? id : undefined);
  const update = (i: number, s: QuickStep) => setDraft((d) => d.map((x, j) => (j === i ? s : x)));
  const setAction = (i: number, k: number, a: QuickStepAction) =>
    update(i, { ...draft[i]!, actions: draft[i]!.actions.map((x, j) => (j === k ? a : x)) });

  const valid = draft.every((s) => s.name.trim() && s.actions.length > 0 && s.actions.every((a) => !needsLabel(a.action) || a.labelId));
  const submit = async () => {
    setBusy(true);
    try {
      // With those another device added since this dialog was opened.
      await save((now) => ({ quickSteps: [...draft.map((s) => ({ ...s, name: s.name.trim() })), ...now.quickSteps.filter((s) => !opened.has(s.id))] }));
      message.success(t("quickSteps.saved"));
      onClose();
    } catch {
      message.error(t("errors.actionFailed"));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal open title={t("quickSteps.manage")} onCancel={onClose} onOk={() => void submit()} okText={t("quickSteps.save")}
      okButtonProps={{ loading: busy, disabled: !valid }} width={640} destroyOnHidden>
      <Typography.Paragraph type="secondary">{t("quickSteps.intro")}</Typography.Paragraph>
      <Space direction="vertical" style={{ inlineSize: "100%" }} size="middle">
        {draft.map((s, i) => (
          <div key={s.id} className="bm-quickstep">
            <Space.Compact style={{ inlineSize: "100%" }}>
              <Input value={s.name} maxLength={40} placeholder={t("quickSteps.name")} aria-label={t("quickSteps.name")} dir="auto"
                onChange={(e) => update(i, { ...s, name: e.target.value })} />
              <Button danger icon={<DeleteOutlined />} aria-label={t("quickSteps.remove", { name: s.name })}
                onClick={() => setDraft((d) => d.filter((_, j) => j !== i))} />
            </Space.Compact>
            {s.actions.map((a, k) => (
              <Space key={k} wrap className="bm-quickstep-action">
                <Select style={{ minInlineSize: 200 }} value={a.action} aria-label={t("quickSteps.action")}
                  options={quickStepActions.map((x) => ({ value: x, label: t(`quickSteps.actions.${x}`) }))}
                  onChange={(v) => setAction(i, k, { action: v, labelId: needsLabel(v) ? a.labelId : null })} />
                {needsLabel(a.action) && (
                  <Select style={{ minInlineSize: 180 }} value={chosen(a.labelId)} loading={labels.isPending} placeholder={t("quickSteps.label")} aria-label={t("quickSteps.label")}
                    options={userLabels.map((l) => ({ value: l.id, label: l.name }))} onChange={(v) => setAction(i, k, { ...a, labelId: v })} />
                )}
                <Button type="text" icon={<DeleteOutlined />} aria-label={t("quickSteps.removeAction")}
                  onClick={() => update(i, { ...s, actions: s.actions.filter((_, j) => j !== k) })} />
              </Space>
            ))}
            {s.actions.length < MaxActions && (
              <Button size="small" type="link" icon={<PlusOutlined />} onClick={() => update(i, { ...s, actions: [...s.actions, { action: "markRead", labelId: null }] })}>
                {t("quickSteps.addAction")}
              </Button>
            )}
          </div>
        ))}
        {draft.length < MaxSteps && (
          <Button icon={<PlusOutlined />} onClick={() => setDraft((d) => [...d, { id: crypto.randomUUID().replace(/-/g, ""), name: "", actions: [{ action: "markRead", labelId: null }, { action: "archive", labelId: null }] }])}>
            {t("quickSteps.new")}
          </Button>
        )}
      </Space>
    </Modal>
  );
}
