import { useEffect, useState, useRef } from "react";
import { App, Avatar, Button, Checkbox, DatePicker, Dropdown, Empty, Input, List, Modal, Pagination, Select, Space, Tabs, Tag, Typography, Upload } from "antd";
import { CalendarOutlined, ContactsOutlined, DeleteOutlined, DownloadOutlined, EditOutlined, FlagOutlined, MailOutlined, MergeCellsOutlined, MinusCircleOutlined, PlusOutlined, SettingOutlined, ShareAltOutlined, TeamOutlined, UploadOutlined, UserOutlined, StarFilled, StarOutlined, SearchOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { SearchInput } from "../../SearchInput";
import { useTranslation } from "react-i18next";
import { ApiError } from "../../api/client";
import { pickerToday } from "../../picker";
import { usePickerFormats, useUserFormat } from "../../session";
import { useAsk } from "../../useAsk";
import { useCompose } from "../compose/composeStore";
import { emptyDraft } from "../compose/composeApi";
import { useNavigate, useSearchParams } from "react-router-dom";
import dayjs from "dayjs";
import { tasksApi } from "../tasks/tasksApi";
import { ContactSharing } from "./ContactSharing";
import { MailMerge } from "./MailMerge";
import { birthdayLabel, contactKeys, contactsApi, photoVersion, type Contact, type ContactInput, type LabeledValue } from "./contactsApi";

/** Contacts (PROMPT 6.10): personal contacts and groups, "Other contacts" saved automatically, the organisation directory. */
/** A birthday with or without its year; null when the year is wanted and not known: the date is picked again, never made up (BUG-673). */
export const withYear = (birthday: string, noYear: boolean, year: string | null): string | null =>
  noYear ? `--${birthday.slice(-5)}` : year ? `${year}-${birthday.slice(-5)}` : null;

export function ContactsPage() {
  const { t } = useTranslation();
  const [tab, setTab] = useState("mine");
  return (
    <section aria-labelledby="contacts-title">
      <Typography.Title level={4} id="contacts-title" className="bm-visually-hidden">{t("contacts.title")}</Typography.Title>
      <Tabs activeKey={tab} onChange={setTab} items={[
        { key: "mine", label: t("contacts.mine"), children: <ContactList other={false} /> },
        { key: "favorites", label: t("contacts.favorites"), children: <ContactList other={false} favorites /> },
        { key: "other", label: t("contacts.other"), children: <ContactList other /> },
        { key: "dir", label: t("contacts.directory"), children: <Directory /> },
      ]} />
    </section>
  );
}

function download(blob: Blob, name: string) {
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = name;
  a.click();
  URL.revokeObjectURL(url);
}

function ContactList({ other, favorites = false }: { other: boolean; favorites?: boolean }) {
  const { t, i18n } = useTranslation();
  const { message, modal } = App.useApp();
  const qc = useQueryClient();
  const openCompose = useCompose((s) => s.open);
  const ask = useAsk();
  // "Open contact" from a birthday on the calendar arrives as ?q=name.
  const [params] = useSearchParams();
  const [q, setQ] = useState(other ? "" : params.get("q") ?? "");
  const [group, setGroup] = useState<string | null>(null);
  const [page, setPage] = useState(1);
  const [edit, setEdit] = useState<{ id: string | null; value: ContactInput } | null>(null);
  // Closed by hand after a choice: on touch screens the menu stayed open over the page (BUG-126).
  const [manage, setManage] = useState(false);
  const [sharing, setSharing] = useState(false);
  const file = useRef<HTMLInputElement>(null);
  // Contacts a colleague shared with me (read only), chosen in "Contacts of".
  const [owner, setOwner] = useState<string | null>(null);
  const shares = useQuery({ queryKey: contactKeys.shares, queryFn: contactsApi.shares, enabled: !other });
  const readOnly = owner !== null;
  const navigate = useNavigate();
  const tz = useUserFormat().timeZone;
  const list = useQuery({ queryKey: [...contactKeys.all, q, group, other, page, owner, favorites], queryFn: () => contactsApi.list(q, readOnly ? null : group, other, page, owner, favorites) });
  // The last page can be emptied by deleting: the list looked empty, without a way back.
  const emptied = page > 1 && list.data?.items.length === 0;
  useEffect(() => { if (emptied) setPage((p) => Math.max(1, p - 1)); }, [emptied, page]);
  const followUp = async (c: Contact) => {
    try {
      await tasksApi.create({ title: t("contacts.followUpTitle", { name: c.displayName }), notes: c.emails[0]?.value ?? null,
        dueDate: pickerToday(tz).add(1, "day").format("YYYY-MM-DD"), important: false, completed: false });
      message.success(t("contacts.followUpDone"));
    } catch (e) {
      fail(e);
    }
  };
  const groups = useQuery({ queryKey: contactKeys.groups, queryFn: contactsApi.groups, enabled: !other });
  // With the groups: their number of people changes with every import, merge and deletion.
  const refresh = () => Promise.all([contactKeys.all, contactKeys.groups].map((queryKey) => qc.invalidateQueries({ queryKey })));
  const fail = (e: unknown) => void message.error(e instanceof ApiError ? e.title : t("errors.generic"));

  const importFile = async (file: File) => {
    try {
      const r = await contactsApi.importFile(file, group);
      const done = t("contacts.imported", { created: r.created, merged: r.merged });
      if (r.skipped > 0) message.warning(`${done} ${t("contacts.importSkipped", { count: r.skipped })}`, 8);
      else message.success(done);
      await refresh();
    } catch (e) {
      fail(e);
    }
  };

  const merge = async () => {
    if (!(await ask(t("contacts.mergeDuplicates"), t("contacts.mergeAsk"), t("contacts.mergeDuplicates")))) return;
    await contactsApi.mergeDuplicates().then(async (n) => { message.success(t("contacts.merged", { count: n })); await refresh(); }, fail);
  };

  const newGroup = () => {
    let name = "";
    modal.confirm({
      title: t("contacts.newGroup"),
      // antd gives the focus to a button of this dialog, or to what is told here once it is drawn.
      autoFocusButton: null,
      content: <Input ref={(x) => { if (x) window.setTimeout(() => x.focus()); }} maxLength={200} aria-label={t("contacts.groupName")} onChange={(e) => { name = e.target.value; }} />,
      // Closed only when saved: the name typed was gone with a failure (BUG-673).
      onOk: (close: () => void) => {
        if (!name.trim()) return;
        void contactsApi.saveGroup(null, name.trim()).then(() => {
          close();
          return qc.invalidateQueries({ queryKey: contactKeys.groups });
        }).catch(fail);
      },
    });
  };

  const toInput = (c: Contact): ContactInput => ({ displayName: c.displayName, emails: c.emails, phones: c.phones, org: c.org, title: c.title, notes: c.notes, groupIds: c.groupIds,
    department: c.department, website: c.website, addresses: c.addresses ?? [], birthday: c.birthday, nickname: c.nickname, manager: c.manager, anniversary: c.anniversary });

  return (
    <>
      <Space wrap className="bm-contacts-bar">
        {!other && !readOnly && (
          <Button type="primary" icon={<PlusOutlined />} onClick={() => setEdit({ id: null, value: { displayName: "", emails: [{ value: "", label: null }], phones: [], org: null, title: null, notes: null, groupIds: group ? [group] : [],
            department: null, website: null, addresses: [], birthday: null, nickname: null, manager: null, anniversary: null } })}>
            {t("contacts.new")}
          </Button>
        )}
        <SearchInput defaultValue={q} placeholder={t("contacts.search")} aria-label={t("contacts.search")} onSearch={(v) => { setQ(v); setPage(1); }} />
        {!other && (shares.data?.withMe.length ?? 0) > 0 && (
          <Select className="bm-filter-select" value={owner ?? ""} onChange={(v: string) => { setOwner(v || null); setPage(1); }} aria-label={t("contacts.share.of")}
            options={[{ value: "", label: t("contacts.share.mine") }, ...(shares.data?.withMe ?? []).map((s) => ({ value: s.userId, label: t("contacts.share.theirs", { name: s.name }) }))]} />
        )}
        {!other && !readOnly && (
          <>
            <Select className="bm-filter-select" value={group ?? ""} onChange={(v: string) => { setGroup(v || null); setPage(1); }} aria-label={t("contacts.group")}
              options={[{ value: "", label: t("contacts.allContacts") }, ...(groups.data ?? []).map((g) => ({ value: g.id, label: `${g.name} (${g.members})` }))]} />
            <Button icon={<TeamOutlined />} onClick={newGroup}>{t("contacts.newGroup")}</Button>
            {group && <MailMerge groupId={group} groupName={groups.data?.find((g) => g.id === group)?.name ?? ""} />}
            {group && (
              <Button danger icon={<DeleteOutlined />} onClick={() => modal.confirm({ title: t("contacts.deleteGroup"), okButtonProps: { danger: true },
                onOk: async () => { await contactsApi.deleteGroup(group); setGroup(null); await refresh(); } })}>
                {t("contacts.deleteGroup")}
              </Button>
            )}
            {/* Outlook "Manage contacts": what is seldom needed is in one menu, New contact stands first. */}
            <Dropdown trigger={["click"]} open={manage} onOpenChange={setManage} menu={{ items: [
              { key: "import", icon: <UploadOutlined />, label: t("contacts.import") },
              { key: "vcf", icon: <DownloadOutlined />, label: t("contacts.exportAs", { format: "vCard (.vcf)" }) },
              { key: "csv", icon: <DownloadOutlined />, label: t("contacts.exportAs", { format: "CSV (Google)" }) },
              { type: "divider" },
              { key: "share", icon: <ShareAltOutlined />, label: t("contacts.share.button") },
              { key: "merge", icon: <MergeCellsOutlined />, label: t("contacts.mergeDuplicates") },
            ], onClick: ({ key }) => {
              setManage(false);
              if (key === "import") file.current?.click();
              else if (key === "share") setSharing(true);
              else if (key === "merge") void merge();
              else void contactsApi.exportFile(key as "vcf" | "csv", group).then((b) => download(b, `contacts.${key}`), fail);
            } }}>
              <Button icon={<SettingOutlined />}>{t("contacts.manage")}</Button>
            </Dropdown>
            <input ref={file} type="file" hidden accept=".vcf,.csv,text/vcard,text/csv" aria-label={t("contacts.import")}
              onChange={(e) => { const f = e.target.files?.[0]; e.target.value = ""; if (f) void importFile(f); }} />
            <ContactSharing open={sharing} onClose={() => setSharing(false)} />
          </>
        )}
      </Space>
      {list.data && list.data.items.length === 0 && <Empty description={t(other ? "contacts.noneOther" : "contacts.none")} />}
      <List className="bm-settings-list bm-list-wrap" dataSource={list.data?.items ?? []} renderItem={(c) => (
        <List.Item actions={[
          ...(c.emails[0] ? [<Button key="m" type="text" icon={<MailOutlined />} aria-label={t("contacts.write", { name: c.displayName })}
            onClick={() => openCompose({ initial: { ...emptyDraft(), to: [{ name: c.displayName, address: c.emails[0]!.value }] } })} />] : []),
          // Outlook contact card "Emails": the mail exchanged with this person (any of their addresses).
          ...(c.emails[0] ? [<Button key="mails" type="text" icon={<SearchOutlined />} aria-label={t("contacts.mails", { name: c.displayName })}
            onClick={() => navigate(`/mail/search?q=${encodeURIComponent(c.emails.map((e) => `from:${e.value} OR to:${e.value}`).join(" OR "))}`)} />] : []),
          // Outlook: "Meeting" and "Follow Up" from a contact.
          ...(c.emails[0] ? [<Button key="meet" type="text" icon={<CalendarOutlined />} aria-label={t("contacts.meet", { name: c.displayName })}
            onClick={() => navigate(`/calendar?meet=1&title=&guests=${encodeURIComponent(c.emails[0]!.value)}`)} />] : []),
          <Button key="follow" type="text" icon={<FlagOutlined />} aria-label={t("contacts.followUp", { name: c.displayName })} onClick={() => void followUp(c)} />,
          ...(readOnly ? [] : [
            ...(!other && !readOnly ? [
              <Button key="fav" type="text" icon={c.isFavorite ? <StarFilled /> : <StarOutlined />} aria-pressed={!!c.isFavorite}
                aria-label={t(c.isFavorite ? "contacts.unfavorite" : "contacts.favorite", { name: c.displayName })}
                onClick={() => void contactsApi.setFavorite(c.id, !c.isFavorite).then(() => qc.invalidateQueries({ queryKey: contactKeys.all }))} />,
            ] : []),
            <Button key="e" type="text" icon={<EditOutlined />} aria-label={other ? t("contacts.save") : t("contacts.edit")} onClick={() => setEdit({ id: c.id, value: toInput(c) })} />,
            <Button key="d" type="text" danger icon={<DeleteOutlined />} aria-label={t("contacts.delete")}
              onClick={() => modal.confirm({ title: t("contacts.deleteConfirm", { name: c.displayName }), okButtonProps: { danger: true },
                onOk: async () => { await contactsApi.remove([c.id]); await refresh(); } })} />,
          ]),
        ]}>
          <List.Item.Meta
            avatar={<ContactAvatar c={c} photo={!readOnly} />}
            title={c.displayName}
            description={[c.emails.map((e) => e.value).join(", "), c.phones[0]?.value, [c.title, c.department, c.org].filter(Boolean).join(", "),
              c.birthday ? `🎂 ${birthdayLabel(c.birthday, i18n.language)}` : null,
              c.anniversary ? t("contacts.anniversaryOn", { date: birthdayLabel(c.anniversary, i18n.language) }) : null,
              c.manager ? t("contacts.managerIs", { name: c.manager }) : null].filter(Boolean).join(" · ")}
          />
          {c.groupIds.map((g) => <Tag key={g}>{groups.data?.find((x) => x.id === g)?.name}</Tag>)}
        </List.Item>
      )} />
      {list.data && list.data.total > 50 && (
        <Pagination current={page} pageSize={50} total={list.data.total} onChange={setPage} showSizeChanger={false} />
      )}
      {edit && (
        <ContactEditor id={edit.id} value={edit.value} groups={groups.data ?? []} onClose={() => setEdit(null)}
          onSaved={() => { setEdit(null); void refresh(); }} />
      )}
    </>
  );
}

function ContactAvatar({ c, photo = true }: { c: Contact; photo?: boolean }) {
  const [src, setSrc] = useState<string | null>(null);
  const version = photoVersion(c.id);
  useEffect(() => {
    if (!c.hasPhoto || !photo) return;
    let url: string | null = null;
    void contactsApi.photo(c.id).then((b) => { url = URL.createObjectURL(b); setSrc(url); }, () => setSrc(null));
    return () => { if (url) URL.revokeObjectURL(url); };
  }, [c.id, c.hasPhoto, photo, version]);
  return src ? <Avatar src={src} alt="" /> : <Avatar icon={<UserOutlined />} />;
}

/** Postal addresses (one text per address, as Outlook shows them). */
function AddressRows({ values, onChange }: { values: LabeledValue[]; onChange: (v: LabeledValue[]) => void }) {
  const { t } = useTranslation();
  return (
    <Space direction="vertical" className="bm-full">
      <Typography.Text strong>{t("contacts.addresses")}</Typography.Text>
      {values.map((v, i) => (
        <Space.Compact key={i} className="bm-full">
          <Input.TextArea value={v.value} aria-label={t("contacts.address")} maxLength={1000} autoSize={{ minRows: 1, maxRows: 3 }}
            onChange={(e) => onChange(values.map((x, j) => (j === i ? { ...x, value: e.target.value } : x)))} />
          <Select className="bm-label-select" value={v.label ?? ""} aria-label={t("contacts.kind")}
            onChange={(k: string) => onChange(values.map((x, j) => (j === i ? { ...x, label: k || null } : x)))}
            options={[{ value: "", label: "—" }, ...["work", "home", "other"].map((k) => ({ value: k, label: t(`contacts.kinds.${k}`) }))]} />
          <Button icon={<MinusCircleOutlined />} aria-label={t("contacts.removeValue")} onClick={() => onChange(values.filter((_, j) => j !== i))} />
        </Space.Compact>
      ))}
      {values.length < 10 && (
        <Button type="dashed" icon={<PlusOutlined />} onClick={() => onChange([...values, { value: "", label: null }])}>{t("contacts.addAddress")}</Button>
      )}
    </Space>
  );
}

function ValueRows({ label, values, onChange, type }: { label: string; values: LabeledValue[]; onChange: (v: LabeledValue[]) => void; type: "email" | "tel" }) {
  const { t } = useTranslation();
  return (
    <Space direction="vertical" className="bm-full">
      <Typography.Text strong>{label}</Typography.Text>
      {values.map((v, i) => (
        <Space.Compact key={i} className="bm-full">
          <Input type={type} value={v.value} aria-label={label} maxLength={type === "tel" ? 50 : 320} onChange={(e) => onChange(values.map((x, j) => (j === i ? { ...x, value: e.target.value } : x)))} />
          <Select className="bm-label-select" value={v.label ?? ""} aria-label={t("contacts.kind")}
            onChange={(k: string) => onChange(values.map((x, j) => (j === i ? { ...x, label: k || null } : x)))}
            options={[{ value: "", label: "—" }, ...["work", "home", "mobile", "other"].map((k) => ({ value: k, label: t(`contacts.kinds.${k}`) }))]} />
          <Button icon={<MinusCircleOutlined />} aria-label={t("contacts.removeValue")} onClick={() => onChange(values.filter((_, j) => j !== i))} />
        </Space.Compact>
      ))}
      <Button type="dashed" icon={<PlusOutlined />} onClick={() => onChange([...values, { value: "", label: null }])}>{t("contacts.add")}</Button>
    </Space>
  );
}

function ContactEditor({ id, value, groups, onClose, onSaved }: {
  id: string | null; value: ContactInput; groups: { id: string; name: string }[]; onClose: () => void; onSaved: () => void;
}) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const [c, setC] = useState(value);
  const [photo, setPhoto] = useState<File | null>(null);
  const dates = usePickerFormats();
  const birthYear = useRef(value.birthday && !value.birthday.startsWith("--") ? value.birthday.slice(0, 4) : null);
  // A new contact whose photo was refused is saved already: saving again changes it instead of adding a second one (BUG-611).
  const [savedId, setSavedId] = useState(id);
  const [busy, setBusy] = useState(false);
  const save = async () => {
    setBusy(true);
    try {
      const clean = { ...c, emails: c.emails.filter((e) => e.value.trim()), phones: c.phones.filter((p) => p.value.trim()), addresses: c.addresses.filter((a) => a.value.trim()) };
      const saved = await contactsApi.save(savedId, clean);
      setSavedId(saved);
      if (photo) await contactsApi.setPhoto(saved, photo);
      onSaved();
    } catch (e) {
      message.error(e instanceof ApiError ? e.title : t("errors.generic"));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal open width="min(640px, 96vw)" title={id ? t("contacts.edit") : t("contacts.new")} onCancel={savedId === id ? onClose : onSaved} onOk={() => void save()} confirmLoading={busy} okText={t("contacts.save")}>
      <Space direction="vertical" className="bm-full">
        <Input value={c.displayName} maxLength={300} placeholder={t("contacts.name")} aria-label={t("contacts.name")} onChange={(e) => setC({ ...c, displayName: e.target.value })} />
        <Input value={c.nickname ?? ""} maxLength={300} placeholder={t("contacts.nickname")} aria-label={t("contacts.nickname")} onChange={(e) => setC({ ...c, nickname: e.target.value || null })} />
        <ValueRows label={t("contacts.emails")} type="email" values={c.emails} onChange={(emails) => setC({ ...c, emails })} />
        <ValueRows label={t("contacts.phones")} type="tel" values={c.phones} onChange={(phones) => setC({ ...c, phones })} />
        <Input value={c.org ?? ""} maxLength={300} placeholder={t("contacts.org")} aria-label={t("contacts.org")} onChange={(e) => setC({ ...c, org: e.target.value || null })} />
        <Input value={c.title ?? ""} maxLength={300} placeholder={t("contacts.jobTitle")} aria-label={t("contacts.jobTitle")} onChange={(e) => setC({ ...c, title: e.target.value || null })} />
        <Input value={c.department ?? ""} maxLength={300} placeholder={t("contacts.department")} aria-label={t("contacts.department")}
          onChange={(e) => setC({ ...c, department: e.target.value || null })} />
        <Input value={c.manager ?? ""} maxLength={300} placeholder={t("contacts.manager")} aria-label={t("contacts.manager")}
          onChange={(e) => setC({ ...c, manager: e.target.value || null })} />
        <Input value={c.website ?? ""} maxLength={2000} type="url" placeholder={t("contacts.website")} aria-label={t("contacts.website")}
          onChange={(e) => setC({ ...c, website: e.target.value || null })} />
        <Space wrap>
          <DatePicker value={c.birthday && !c.birthday.startsWith("--") ? dayjs(c.birthday) : c.birthday ? dayjs(`2000${c.birthday.slice(1)}`) : null}
            format={c.birthday?.startsWith("--") ? dates.dayMonth : dates.date} placeholder={t("contacts.birthday")} aria-label={t("contacts.birthday")}
            onChange={(d) => {
              const noYear = !!c.birthday?.startsWith("--");
              if (!noYear) birthYear.current = d ? d.format("YYYY") : null;
              setC({ ...c, birthday: d ? d.format(noYear ? "--MM-DD" : "YYYY-MM-DD") : null });
            }} />
          <Checkbox checked={!!c.birthday?.startsWith("--")} disabled={!c.birthday}
            onChange={(e) => setC({ ...c, birthday: c.birthday ? withYear(c.birthday, e.target.checked, birthYear.current) : null })}>
            {t("contacts.noYear")}
          </Checkbox>
          <DatePicker value={c.anniversary && !c.anniversary.startsWith("--") ? dayjs(c.anniversary) : null} format={dates.date}
            placeholder={t("contacts.anniversary")} aria-label={t("contacts.anniversary")}
            onChange={(d) => setC({ ...c, anniversary: d ? d.format("YYYY-MM-DD") : null })} />
        </Space>
        <AddressRows values={c.addresses} onChange={(addresses) => setC({ ...c, addresses })} />
        <Input.TextArea value={c.notes ?? ""} maxLength={10_000} autoSize={{ minRows: 2, maxRows: 6 }} placeholder={t("contacts.notes")} aria-label={t("contacts.notes")}
          onChange={(e) => setC({ ...c, notes: e.target.value || null })} />
        {groups.length > 0 && (
          <Select mode="multiple" className="bm-full" value={c.groupIds} onChange={(groupIds) => setC({ ...c, groupIds })} aria-label={t("contacts.group")}
            placeholder={t("contacts.group")} options={groups.map((g) => ({ value: g.id, label: g.name }))} />
        )}
        <Upload accept="image/jpeg,image/png" maxCount={1} beforeUpload={(f) => { setPhoto(f); return false; }} onRemove={() => setPhoto(null)}>
          <Button icon={<UserOutlined />}>{t("contacts.photo")}</Button>
        </Upload>
      </Space>
    </Modal>
  );
}

/** The server lists no more than this of each kind (ListDirectoryHandler). */
const DirectoryCaps = { USER: 500, GROUP: 200, SHARED: 200, CONTACT: 200 };

function Directory() {
  const { t } = useTranslation();
  const [q, setQ] = useState("");
  const openCompose = useCompose((s) => s.open);
  const dir = useQuery({ queryKey: ["directory", q], queryFn: () => contactsApi.directory(q) });
  return (
    <>
      <SearchInput placeholder={t("contacts.searchDirectory")} aria-label={t("contacts.searchDirectory")} onSearch={setQ} className="bm-contacts-bar" />
      {dir.data && dir.data.length === 0 && <Empty description={t("contacts.noneDirectory")} />}
      {(Object.entries(DirectoryCaps) as [keyof typeof DirectoryCaps, number][]).some(([kind, cap]) => (dir.data ?? []).filter((e) => e.kind === kind).length >= cap)
        && <Typography.Paragraph type="secondary">{t("contacts.directoryCut")}</Typography.Paragraph>}
      <List className="bm-settings-list" dataSource={dir.data ?? []} renderItem={(e) => (
        <List.Item actions={[<Button key="m" type="text" icon={<MailOutlined />} aria-label={t("contacts.write", { name: e.name })}
          onClick={() => openCompose({ initial: { ...emptyDraft(), to: [{ name: e.name, address: e.email }] } })} />]}>
          <List.Item.Meta avatar={<Avatar icon={e.kind === "USER" ? <UserOutlined /> : e.kind === "CONTACT" ? <ContactsOutlined /> : <TeamOutlined />} />} title={e.name}
            description={[e.email, e.orgUnit, e.kind !== "USER" ? t(`contacts.kindOf.${e.kind}`) : null].filter(Boolean).join(" · ")} />
        </List.Item>
      )} />
    </>
  );
}
