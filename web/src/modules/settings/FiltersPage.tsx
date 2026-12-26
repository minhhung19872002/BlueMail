import { useEffect, useRef, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { Alert, App, Button, Checkbox, Empty, Input, List, Modal, Progress, Select, Space, Switch, Tabs, Tag, Typography, Upload } from "antd";
import { ArrowDownOutlined, ArrowUpOutlined, DeleteOutlined, DownloadOutlined, EditOutlined, PlusOutlined, UploadOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { ApiError } from "../../api/client";
import { hasAction, noActions, rulesApi, rulesKeys, type Filter, type FilterActions, type FilterJob, ownLabels } from "./rulesApi";
import { useSaveSettings, useSettings, withChange } from "./settingsApi";
import { useOnce } from "../../useOnce";
import { useTurns } from "../../useTurns";

/** Filters and blocked senders (PROMPT 6.8). Filters run on the server for every delivery. */
export function FiltersPage() {
  const { t } = useTranslation();
  // ?tab=safe|blocked opens that list directly (the ribbon's "Junk email options").
  const tab = new URLSearchParams(window.location.search).get("tab");
  return (
    <section aria-labelledby="filters-title">
      <Typography.Title level={4} id="filters-title">{t("filters.title")}</Typography.Title>
      <Tabs defaultActiveKey={tab === "safe" || tab === "blocked" ? tab : "filters"} items={[
        { key: "filters", label: t("filters.filters"), children: <Filters /> },
        { key: "blocked", label: t("filters.blocked"), children: <Blocked /> },
        { key: "safe", label: t("filters.safe.title"), children: <SafeSenders /> },
      ]} />
    </section>
  );
}

interface Editing {
  id: string | null;
  criteria: string;
  actions: FilterActions;
  isEnabled: boolean;
}

function Filters() {
  const { t } = useTranslation();
  const { message, modal } = App.useApp();
  const qc = useQueryClient();
  const [params, setParams] = useSearchParams();
  const filters = useQuery({ queryKey: rulesKeys.filters, queryFn: rulesApi.filters });
  const [edit, setEdit] = useState<Editing | null>(null);
  const [problems, setProblems] = useState<string[]>([]);

  // "Create filter" from the advanced search arrives as ?criteria=...
  useEffect(() => {
    const c = params.get("criteria");
    if (c) {
      setEdit({ id: null, criteria: c, actions: noActions, isEnabled: true });
      setParams((p) => { p.delete("criteria"); return p; }, { replace: true });
    }
  }, [params, setParams]);

  const refresh = () => qc.invalidateQueries({ queryKey: rulesKeys.filters });
  const inTurn = useTurns(refresh);
  const move = async (index: number, delta: number) => {
    const list = [...(filters.data ?? [])];
    const [f] = list.splice(index, 1);
    list.splice(index + delta, 0, f!);
    await qc.cancelQueries({ queryKey: rulesKeys.filters });
    qc.setQueryData(rulesKeys.filters, list); // shown at once: the next move starts from it
    await inTurn(() => rulesApi.reorder(list.map((x) => x.id)));
  };

  const exportXml = async () => {
    const blob = await rulesApi.exportXml();
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = "mailFilters.xml";
    a.click();
    URL.revokeObjectURL(url);
  };

  const importXml = async (file: File) => {
    try {
      const r = await rulesApi.importXml(file);
      message.success(t("filters.imported", { count: r.imported }));
      setProblems(r.problems.map((p) => t("filters.importProblem", { entry: p.entry, reason: t(`filters.problem.${p.code}`, { defaultValue: p.code }), detail: p.detail ?? "" })));
      await refresh();
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.generic"));
    }
  };

  return (
    <>
      <Space wrap>
        <Button type="primary" icon={<PlusOutlined />} onClick={() => setEdit({ id: null, criteria: "", actions: noActions, isEnabled: true })}>{t("filters.new")}</Button>
        <Upload accept=".xml,application/xml,text/xml" showUploadList={false} beforeUpload={(f) => { void importXml(f); return false; /* or antd sends the file to the page's address as well */ }}>
          <Button icon={<UploadOutlined />}>{t("filters.import")}</Button>
        </Upload>
        <Button icon={<DownloadOutlined />} onClick={() => void exportXml()} disabled={!filters.data?.length}>{t("filters.export")}</Button>
      </Space>
      {problems.length > 0 && (
        <Alert className="bm-banner bm-settings-gap" type="warning" showIcon closable onClose={() => setProblems([])} message={t("filters.importProblems")}
          description={<ul>{problems.map((p, i) => <li key={i}>{p}</li>)}</ul>} />
      )}
      {filters.data && filters.data.length === 0 && <Empty description={t("filters.none")} />}
      <List className="bm-settings-list bm-filter-list" dataSource={filters.data ?? []} renderItem={(f, i) => (
        <List.Item actions={[
          <Button key="up" type="text" icon={<ArrowUpOutlined />} disabled={i === 0} aria-label={t("filters.moveUp")} onClick={() => void move(i, -1)} />,
          <Button key="down" type="text" icon={<ArrowDownOutlined />} disabled={i === (filters.data?.length ?? 0) - 1} aria-label={t("filters.moveDown")}
            onClick={() => void move(i, 1)} />,
          <Button key="e" type="text" icon={<EditOutlined />} aria-label={t("filters.edit")} onClick={() => setEdit({ ...f })} />,
          <Button key="d" type="text" danger icon={<DeleteOutlined />} aria-label={t("filters.delete")}
            onClick={() => modal.confirm({ title: t("filters.deleteConfirm"), okButtonProps: { danger: true },
              onOk: async () => { await rulesApi.deleteFilter(f.id); await refresh(); } })} />,
        ]}>
          <List.Item.Meta
            title={<code className="bm-query">{f.criteria}</code>}
            description={<>
              <ActionSummary f={f} />
              {f.problem && <Alert className="bm-mt-8" type="warning" showIcon message={t("filters.skipped")} />}
            </>}
          />
          {!f.isEnabled && <Tag>{t("filters.disabled")}</Tag>}
        </List.Item>
      )} />
      {edit && <FilterEditor value={edit} onClose={() => setEdit(null)} onChanged={refresh} onSaved={() => setEdit(null)} />}
    </>
  );
}

function ActionSummary({ f }: { f: Filter }) {
  const { t } = useTranslation();
  const labels = useQuery(ownLabels);
  const a = f.actions;
  const parts = [
    a.skipInbox && t("filters.a.skipInbox"), a.markRead && t("filters.a.markRead"), a.star && t("filters.a.star"),
    ...a.labelIds.map((id) => t("filters.a.labelNamed", { name: labels.data?.labels.find((l) => l.id === id)?.name ?? "?" })),
    a.forwardTo && t("filters.a.forwardTo", { address: a.forwardTo }), a.trash && t("filters.a.trash"), a.neverSpam && t("filters.a.neverSpam"), a.stopProcessing && t("filters.a.stopProcessing"),
    a.important === "ALWAYS" && t("filters.a.alwaysImportant"), a.important === "NEVER" && t("filters.a.neverImportant"),
    a.category && t("filters.a.categoryNamed", { name: t(`filters.cat.${a.category}`) }),
  ].filter(Boolean);
  return <span>{parts.join(" · ")}</span>;
}

/** `onChanged` reads the list again, before the dialog closes: opened again at once it showed the filter as it was before. */
function FilterEditor({ value, onClose, onChanged, onSaved }: { value: Editing; onClose: () => void; onChanged: () => Promise<unknown>; onSaved: () => void }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const [edit, setEdit] = useState(value);
  const [error, setError] = useState<string | null>(null);
  const [count, setCount] = useState<number | null>(null);
  const [applyExisting, setApplyExisting] = useState(false);
  const [job, setJob] = useState<FilterJob | null>(null);
  const [saved, setSaved] = useState(false);
  const timer = useRef<number | null>(null);
  const labels = useQuery(ownLabels);
  const forwarding = useQuery({ queryKey: rulesKeys.forwarding, queryFn: rulesApi.forwarding });
  const a = edit.actions;
  const set = (patch: Partial<FilterActions>) => setEdit((e) => ({ ...e, actions: { ...e.actions, ...patch } }));

  useEffect(() => () => { if (timer.current) window.clearInterval(timer.current); }, []);

  // Preview: how many conversations match now (also catches broken queries early).
  useEffect(() => {
    const q = edit.criteria.trim();
    setCount(null);
    setError(null);
    if (!q) return;
    let current = true; // a late answer is about the text typed before
    const h = window.setTimeout(() => {
      rulesApi.matches(q).then((n) => { if (current) setCount(n); }, (e: unknown) => { if (current) setError(e instanceof ApiError ? e.title : t("errors.generic")); });
    }, 400);
    return () => { current = false; window.clearTimeout(h); };
  }, [edit.criteria, t]);

  // The box "also apply to N" is gone while N is counted: saving then left existing mail alone without a word (BUG-763).
  const counting = applyExisting && count === null && error === null;
  const [busy, once] = useOnce();
  const save = async () => {
    try {
      const id = await rulesApi.saveFilter({ ...edit, criteria: edit.criteria.trim() });
      // Saved from here on: when applying it to existing mail fails, saving again must not add a second one (BUG-613).
      setEdit((x) => ({ ...x, id }));
      setSaved(true);
      message.success(t("filters.saved"));
      await onChanged();
      if (applyExisting && count) {
        const started = await rulesApi.apply(id);
        setJob(started);
        timer.current = window.setInterval(() => {
          void rulesApi.job(started.id).then((j) => {
            setJob(j);
            if (timer.current && (j.status === "DONE" || j.status === "FAILED")) {
              window.clearInterval(timer.current);
              timer.current = null;
              if (j.status === "DONE") onSaved();
            }
          }, () => undefined); // asked again in a second
        }, 1000);
        return;
      }
      onSaved();
    } catch (e) {
      // Said where it is seen: the box at the top is out of sight from the save button on a phone, and it is not wrong when the server is away.
      const why = e instanceof ApiError ? e.title : t("errors.generic");
      message.error(why);
      if (e instanceof ApiError && e.status >= 400 && e.status < 500) setError(why);
    }
  };

  // Also those hidden in the folder list: a filter naming one showed its number.
  const custom = (labels.data?.labels ?? []).filter((l) => l.systemKey === null);
  const verified = (forwarding.data?.addresses ?? []).filter((x) => x.verified);

  return (
    <Modal open width="min(680px, 96vw)" title={edit.id ? t("filters.edit") : t("filters.new")} onCancel={saved ? onSaved : onClose} onOk={() => void once(save)} confirmLoading={busy}
      okText={t("filters.save")} okButtonProps={{ disabled: !edit.criteria.trim() || !hasAction(a) || job !== null || counting }}>
      <Space direction="vertical" className="bm-full">
        <label htmlFor="filter-criteria">{t("filters.criteria")}</label>
        <Input.TextArea id="filter-criteria" autoSize={{ minRows: 1, maxRows: 4 }} maxLength={2000} value={edit.criteria} placeholder={t("filters.criteriaHint")}
          onChange={(e) => setEdit({ ...edit, criteria: e.target.value })} status={error ? "error" : undefined} />
        {error && <Typography.Text type="danger" role="alert">{error}</Typography.Text>}
        {count !== null && <Typography.Text type="secondary">{t("filters.matchesNow", { count })}</Typography.Text>}
        <Typography.Text strong>{t("filters.whenMatches")}</Typography.Text>
        <Checkbox checked={a.skipInbox} onChange={(e) => set({ skipInbox: e.target.checked })}>{t("filters.a.skipInbox")}</Checkbox>
        <Checkbox checked={a.markRead} onChange={(e) => set({ markRead: e.target.checked })}>{t("filters.a.markRead")}</Checkbox>
        <Checkbox checked={a.star} onChange={(e) => set({ star: e.target.checked })}>{t("filters.a.star")}</Checkbox>
        <Space wrap>
          <span>{t("filters.a.label")}</span>
          <Select mode="multiple" className="bm-filter-select" value={a.labelIds} onChange={(v) => set({ labelIds: v })} aria-label={t("filters.a.label")}
            options={custom.map((l) => ({ value: l.id, label: l.name }))} />
        </Space>
        <Space wrap>
          <span>{t("filters.a.forward")}</span>
          <Select className="bm-filter-select" allowClear value={a.forwardTo ?? undefined} onChange={(v?: string) => set({ forwardTo: v ?? null })}
            aria-label={t("filters.a.forward")} placeholder={verified.length ? undefined : t("filters.noVerified")} disabled={!verified.length && !a.forwardTo}
            options={verified.map((x) => ({ value: x.targetEmail, label: x.targetEmail }))} />
        </Space>
        <Checkbox checked={a.trash} onChange={(e) => set({ trash: e.target.checked })}>{t("filters.a.trash")}</Checkbox>
        <Checkbox checked={a.neverSpam} onChange={(e) => set({ neverSpam: e.target.checked })}>{t("filters.a.neverSpam")}</Checkbox>
        <Checkbox checked={!!a.stopProcessing} onChange={(e) => set({ stopProcessing: e.target.checked })}>{t("filters.a.stopProcessing")}</Checkbox>
        <Space wrap>
          <span>{t("filters.a.important")}</span>
          <Select className="bm-filter-select" value={a.important ?? ""} onChange={(v: string) => set({ important: (v || null) as FilterActions["important"] })}
            aria-label={t("filters.a.important")}
            options={[{ value: "", label: t("filters.unchanged") }, { value: "ALWAYS", label: t("filters.a.alwaysImportant") }, { value: "NEVER", label: t("filters.a.neverImportant") }]} />
        </Space>
        <Space wrap>
          <span>{t("filters.a.category")}</span>
          <Select className="bm-filter-select" value={a.category ?? ""} onChange={(v: string) => set({ category: (v || null) as FilterActions["category"] })}
            aria-label={t("filters.a.category")}
            options={[{ value: "", label: t("filters.unchanged") }, ...(["PRIMARY", "SOCIAL", "PROMOTIONS", "UPDATES", "FORUMS"] as const).map((c) => ({ value: c, label: t(`filters.cat.${c}`) }))]} />
        </Space>
        <Switch checked={edit.isEnabled} onChange={(v) => setEdit({ ...edit, isEnabled: v })} checkedChildren={t("filters.enabled")} unCheckedChildren={t("filters.disabled")} />
        {count !== null && count > 0 && (
          <Checkbox checked={applyExisting} onChange={(e) => setApplyExisting(e.target.checked)}>{t("filters.applyExisting", { count })}</Checkbox>
        )}
        {job && (
          <div role="status">
            <Progress percent={job.total ? Math.round((job.done / job.total) * 100) : 0} status={job.status === "FAILED" ? "exception" : undefined} aria-label={t("common.progress")} />
            {t(job.status === "DONE" ? "filters.jobDone" : job.status === "FAILED" ? "filters.jobFailed" : "filters.jobRunning", { done: job.done, total: job.total })}
          </div>
        )}
      </Space>
    </Modal>
  );
}

/** Outlook "Blocked Encodings List" groups (server BlockedEncodings.Groups). */
const encodingGroups = ["ARABIC", "BALTIC", "CENTRAL_EUROPEAN", "CHINESE_SIMPLIFIED", "CHINESE_TRADITIONAL", "CYRILLIC", "GREEK", "HEBREW", "JAPANESE", "KOREAN", "THAI", "TURKISH"];

function Blocked() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const settings = useSettings();
  const saveSettings = useSaveSettings();
  const blocked = useQuery({ queryKey: rulesKeys.blocked, queryFn: rulesApi.blocked });
  const [value, setValue] = useState("");
  const add = async () => {
    try {
      await rulesApi.block(value.trim());
      setValue("");
      await qc.invalidateQueries({ queryKey: rulesKeys.blocked });
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.generic"));
    }
  };
  return (
    <>
      <Typography.Paragraph type="secondary">{t("filters.blockedHint")}</Typography.Paragraph>
      <Space.Compact className="bm-full">
        <Input value={value} maxLength={320} placeholder={t("filters.blockPlaceholder")} aria-label={t("filters.blockPlaceholder")}
          onChange={(e) => setValue(e.target.value)} onPressEnter={() => void add()} />
        <Button type="primary" onClick={() => void add()} disabled={!value.trim()}>{t("filters.block")}</Button>
      </Space.Compact>
      {blocked.data && blocked.data.length === 0 && <Empty description={t("filters.noneBlocked")} />}
      <List className="bm-settings-list" dataSource={blocked.data ?? []} renderItem={(b) => (
        <List.Item actions={[
          <Button key="u" type="link" onClick={() => void rulesApi.unblock(b.id).then(() => qc.invalidateQueries({ queryKey: rulesKeys.blocked }))}>
            {t("filters.unblock")}
          </Button>,
        ]}>
          {b.addressOrDomain}
        </List.Item>
      )} />
      {settings && (
        // Outlook "International › Blocked Top-Level Domain List".
        <div className="bm-mt-8">
          <Typography.Text strong>{t("filters.tld.title")}</Typography.Text>
          <Typography.Paragraph type="secondary">{t("filters.tld.hint")}</Typography.Paragraph>
          <Select mode="tags" className="bm-full" value={settings.blockedTopLevelDomains} aria-label={t("filters.tld.title")} placeholder={t("filters.tld.placeholder")}
            tokenSeparators={[",", " "]} maxCount={100}
            onChange={(v: string[]) => void saveSettings((now) => ({ blockedTopLevelDomains: withChange(now.blockedTopLevelDomains, settings.blockedTopLevelDomains,
              v.map((x) => x.trim().replace(/^\./, "").toLowerCase()).filter(Boolean)) }))
              .catch((e) => void message.error(e instanceof ApiError ? e.title : t("errors.generic")))}
            options={["ru", "cn", "kp", "ir", "top", "xyz", "click", "zip"].map((x) => ({ value: x, label: "." + x }))} />
          {/* Outlook "Blocked Encodings List". */}
          <Typography.Paragraph strong className="bm-mt-8">{t("filters.encodings.title")}</Typography.Paragraph>
          <Typography.Paragraph type="secondary">{t("filters.encodings.hint")}</Typography.Paragraph>
          <Checkbox.Group value={settings.blockedEncodings} aria-label={t("filters.encodings.title")}
            onChange={(v) => void saveSettings((now) => ({ blockedEncodings: withChange(now.blockedEncodings, settings.blockedEncodings, v as string[]) })).catch((e) => void message.error(e instanceof ApiError ? e.title : t("errors.generic")))}
            options={encodingGroups.map((g) => ({ value: g, label: t(`filters.encodings.${g}`) }))} />
        </div>
      )}
    </>
  );
}

/** Outlook Junk options "Safe Senders": addresses or domains whose mail never goes to Spam (contacts are trusted too). */
function SafeSenders() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const qc = useQueryClient();
  const safe = useQuery({ queryKey: rulesKeys.safe, queryFn: rulesApi.safeSenders });
  const settings = useSettings();
  const saveSettings = useSaveSettings();
  const [value, setValue] = useState("");
  const refresh = () => Promise.all([qc.invalidateQueries({ queryKey: rulesKeys.safe }), qc.invalidateQueries({ queryKey: rulesKeys.blocked })]);
  const add = async () => {
    try {
      await rulesApi.addSafe(value.trim());
      setValue("");
      await refresh();
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.generic"));
    }
  };
  return (
    <>
      <Typography.Paragraph type="secondary">{t("filters.safe.hint")}</Typography.Paragraph>
      <Space.Compact className="bm-full">
        <Input value={value} maxLength={320} placeholder={t("filters.blockPlaceholder")} aria-label={t("filters.safe.add")}
          onChange={(e) => setValue(e.target.value)} onPressEnter={() => void add()} />
        <Button type="primary" onClick={() => void add()} disabled={!value.trim()}>{t("filters.safe.add")}</Button>
      </Space.Compact>
      {safe.data && safe.data.length === 0 && <Empty description={t("filters.safe.none")} />}
      <List className="bm-settings-list" dataSource={safe.data ?? []} renderItem={(b) => (
        <List.Item actions={[
          <Button key="r" type="link" aria-label={t("filters.safe.remove", { address: b.addressOrDomain })}
            onClick={() => void rulesApi.removeSafe(b.id).then(refresh)}>{t("filters.safe.removeShort")}</Button>,
        ]}>
          {b.addressOrDomain}
        </List.Item>
      )} />
      {settings && (
        <Space direction="vertical" className="bm-mt-8 bm-full">
          <Checkbox checked={settings.trustContacts} onChange={(e) => void saveSettings({ trustContacts: e.target.checked })}>{t("filters.safe.trustContacts")}</Checkbox>
          <Checkbox checked={settings.trustPeopleIEmail} onChange={(e) => void saveSettings({ trustPeopleIEmail: e.target.checked })}>{t("filters.safe.trustPeopleIEmail")}</Checkbox>
          {/* Outlook "Safe Recipients": mailing lists the user receives. */}
          <Typography.Text strong>{t("filters.safe.recipients")}</Typography.Text>
          <Typography.Text type="secondary">{t("filters.safe.recipientsHint")}</Typography.Text>
          <Select mode="tags" className="bm-full" value={settings.safeRecipients} aria-label={t("filters.safe.recipients")} placeholder={t("filters.blockPlaceholder")}
            tokenSeparators={[",", " ", ";"]} open={false} maxCount={200}
            onChange={(v: string[]) => void saveSettings((now) => ({ safeRecipients: withChange(now.safeRecipients, settings.safeRecipients, v.map((x) => x.trim().toLowerCase()).filter(Boolean)) }))
              .catch((e) => void message.error(e instanceof ApiError ? e.title : t("errors.generic")))} />
        </Space>
      )}
    </>
  );
}

