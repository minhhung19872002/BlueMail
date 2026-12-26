import { useEffect, useMemo, useState } from "react";
import { App, Input, Modal, Radio, Space, Typography } from "antd";
import { useQueries } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { ApiError } from "../../api/client";
import { listConversations, mailKeys } from "./mailApi";
import { useSaveSettings, useSettings, type SearchFolder } from "../settings/settingsApi";

/** Outlook "New Search Folder" choices, in Outlook's groups, written in the search box's query language. */
export const searchFolderPresets = {
  unread: "is:unread",
  flagged: "is:starred",
  unreadOrFlagged: "{is:unread is:starred}",
  important: "is:important",
  fromAndTo: "",
  from: "",
  toMe: "to:me",
  categorized: "has:userlabels",
  large: "larger:1M",
  old: "older_than:1y",
  attachments: "has:attachment",
  words: "",
  custom: "",
} as const;

export type SearchFolderPreset = keyof typeof searchFolderPresets;

export const searchFolderGroups: { key: string; presets: SearchFolderPreset[] }[] = [
  { key: "reading", presets: ["unread", "flagged", "unreadOrFlagged", "important"] },
  { key: "people", presets: ["fromAndTo", "from", "toMe"] },
  { key: "organizing", presets: ["categorized", "large", "old", "attachments", "words"] },
  { key: "custom", presets: ["custom"] },
];

/** Presets that need something typed: people, words, or the whole query. */
export const presetInput: Partial<Record<SearchFolderPreset, "people" | "words" | "query">> = {
  fromAndTo: "people", from: "people", words: "words", custom: "query",
};

/** Any of several items: one is itself, more are an OR group. */
const anyOf = (parts: string[]) => (parts.length === 1 ? parts[0]! : `{${parts.join(" ")}}`);

/** The query a preset stands for, with what the user typed (people or words, separated by commas). */
export function presetQuery(preset: SearchFolderPreset, input: string): string {
  const kind = presetInput[preset];
  if (kind === "query") return input.trim();
  if (kind === "people") {
    const people = input.split(/[\s,;]+/).map((p) => p.trim()).filter(Boolean);
    if (people.length === 0) return "";
    return anyOf(people.flatMap((p) => (preset === "fromAndTo" ? [`from:${p}`, `to:${p}`] : [`from:${p}`])));
  }
  if (kind === "words") {
    const words = input.split(/[,;]+/).map((w) => w.replace(/"/g, "").trim()).filter(Boolean);
    return words.length === 0 ? "" : anyOf(words.map((w) => `"${w}"`));
  }
  return searchFolderPresets[preset];
}

export const searchFolderPath = (id: string) => `/mail/folder/${id}`;

/** Unread conversations of each search folder (the list API's total), refreshed with the lists. */
export function useSearchFolderCounts(folders: SearchFolder[]): Record<string, number> {
  const results = useQueries({
    queries: folders.map((f) => ({
      queryKey: [...mailKeys.lists, "search-folder-count", f.query],
      queryFn: () => listConversations({ labelId: null, q: `(${f.query}) is:unread` }, null, 1),
      staleTime: 30_000,
    })),
  });
  // Stable while the numbers stay the same (the folder pane is memoised on it).
  const totals = results.map((r) => r.data?.total ?? 0).join(",");
  return useMemo(() => {
    const counts: Record<string, number> = {};
    const n = totals.split(",");
    folders.forEach((f, i) => { counts[f.id] = Number(n[i] ?? 0); });
    return counts;
  }, [folders, totals]);
}

/** Create a search folder from a preset, or save the search on screen (initialQuery). */
export function NewSearchFolder({ open, initialQuery, onClose, onCreated }: {
  open: boolean;
  initialQuery?: string;
  onClose: () => void;
  onCreated: (folder: SearchFolder) => void;
}) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const settings = useSettings();
  const save = useSaveSettings();
  const [preset, setPreset] = useState<SearchFolderPreset>("unread");
  const [input, setInput] = useState("");
  const [name, setName] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (!open) return;
    setPreset(initialQuery ? "custom" : "unread");
    setInput(initialQuery ?? "");
    setName("");
    setError(null);
  }, [open, initialQuery]);

  const folders = settings?.searchFolders ?? [];
  const query = presetQuery(preset, input);
  const inputKind = presetInput[preset];
  const defaultName = inputKind === "query" ? input.trim().slice(0, 40)
    : inputKind ? `${t(`mail.searchFolders.preset.${preset}`)}: ${input.trim()}`.slice(0, 40) : t(`mail.searchFolders.preset.${preset}`);
  const finalName = (name.trim() || defaultName).slice(0, 40);

  const create = async () => {
    if (!query || !finalName) return;
    setBusy(true);
    setError(null);
    try {
      // Run the query once: a broken one is explained here instead of giving a folder that never opens.
      await listConversations({ labelId: null, q: query }, null, 1);
      const folder: SearchFolder = { id: crypto.randomUUID().replace(/-/g, ""), name: finalName, query };
      await save((now) => ({ searchFolders: [...now.searchFolders, folder] }));
      onCreated(folder);
    } catch (e) {
      if (e instanceof ApiError && e.code.startsWith("search_")) setError(e.title ?? e.code);
      else message.error(t("errors.actionFailed"));
    } finally {
      setBusy(false);
    }
  };

  const full = folders.length >= 20;
  return (
    <Modal open={open} title={t("mail.searchFolders.new")} onCancel={onClose} onOk={() => void create()} confirmLoading={busy}
      okText={t("common.create")} okButtonProps={{ disabled: !query || !finalName || full }} destroyOnHidden>
      <Space direction="vertical" className="bm-full">
        {!initialQuery && (
          <Radio.Group value={preset} onChange={(e) => { setPreset(e.target.value as SearchFolderPreset); setError(null); }} aria-label={t("mail.searchFolders.choose")}>
            <div className="bm-sf-presets">
              {searchFolderGroups.map((g) => (
                <div key={g.key} role="group" aria-label={t(`mail.searchFolders.group.${g.key}`)}>
                  <Typography.Text strong className="bm-sf-group">{t(`mail.searchFolders.group.${g.key}`)}</Typography.Text>
                  {g.presets.map((p) => <Radio key={p} value={p}>{t(`mail.searchFolders.preset.${p}`)}</Radio>)}
                </div>
              ))}
            </div>
          </Radio.Group>
        )}
        {inputKind && (
          <Input value={input} onChange={(e) => { setInput(e.target.value); setError(null); }} maxLength={2000}
            placeholder={t(`mail.searchFolders.${inputKind}Placeholder`)} aria-label={t(`mail.searchFolders.${inputKind}Label`)} />
        )}
        <Input value={name} onChange={(e) => setName(e.target.value)} maxLength={40} placeholder={defaultName || t("mail.searchFolders.name")}
          aria-label={t("mail.searchFolders.name")} />
        {query && <Typography.Text type="secondary" className="bm-sf-query">{t("mail.searchFolders.query", { q: query })}</Typography.Text>}
        {error && <Typography.Text type="danger" role="alert">{error}</Typography.Text>}
        {full && <Typography.Text type="warning">{t("mail.searchFolders.full")}</Typography.Text>}
      </Space>
    </Modal>
  );
}
