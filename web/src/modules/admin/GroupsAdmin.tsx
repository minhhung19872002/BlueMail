import { useState } from "react";
import { App, Button, Checkbox, Drawer, Form, Input, Select, Space, Table, Tag, Typography } from "antd";
import { DeleteOutlined, PlusOutlined } from "@ant-design/icons";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { BlueIdPortalNotice } from "../../auth/BlueIdPortalNotice";
import { ApiError } from "../../api/client";
import { useCan } from "../../session";
import { rowOpener } from "../../rowOpener";
import { AdminPermission, adminApi, type Group, type Room, type SharedMailbox } from "./adminApi";
import { UserPicker } from "./UserPicker";
import { useOnce } from "../../useOnce";

type GroupForm = Omit<Group, "id" | "members" | "fromBlueId" | "collaboration">;

/** Groups with posting rules and external members, and shared mailboxes (PROMPT 7.3). */
export function GroupsAdmin() {
  const { t } = useTranslation();
  const { message, modal } = App.useApp();
  const qc = useQueryClient();
  const canEdit = useCan(AdminPermission.GroupsEdit);
  const groups = useQuery({ queryKey: ["admin-groups"], queryFn: adminApi.groups });
  const shared = useQuery({ queryKey: ["admin-shared"], queryFn: adminApi.shared });
  const [editing, setEditing] = useState<Group | "new" | null>(null);
  const [sharedOpen, setSharedOpen] = useState<SharedMailbox | null>(null);
  const fail = (e: unknown) => void message.error(e instanceof ApiError ? e.title : t("errors.generic"));
  const refresh = () => Promise.all([qc.invalidateQueries({ queryKey: ["admin-groups"] }), qc.invalidateQueries({ queryKey: ["admin-shared"] })]);
  const current = editing && editing !== "new" ? groups.data?.find((g) => g.id === editing.id) ?? editing : null;

  return (
    <Space direction="vertical" className="bm-full">
      <Space className="bm-row-between bm-full">
        <Typography.Title level={5}>{t("admin.groups.title")}</Typography.Title>
        {canEdit && <Button icon={<PlusOutlined />} onClick={() => setEditing("new")}>{t("admin.groups.new")}</Button>}
      </Space>
      <Table<Group> rowKey="id" size="small" pagination={false} loading={groups.isPending} dataSource={groups.data ?? []} scroll={{ x: true }}
        onRow={(g) => rowOpener(() => setEditing(g))}
        columns={[
          { title: t("admin.groups.email"), dataIndex: "email" },
          { title: t("admin.groups.name"), render: (_, g) => <span dir="auto">{g.name}</span> },
          { title: t("admin.groups.whoCanPost"), render: (_, g) => t(`admin.groups.post.${g.whoCanPost}`) },
          { title: t("admin.groups.members"), render: (_, g) => g.members.length },
          { title: t("admin.groups.flags"), render: (_, g) => <Space>{g.collaboration && <Tag color="blue">{t("admin.groups.collaboration")}</Tag>}{g.allowExternal && <Tag>{t("admin.groups.external")}</Tag>}{g.moderated && <Tag color="orange">{t("admin.groups.moderated")}</Tag>}</Space> },
        ]} />

      <Typography.Title level={5}>{t("admin.shared.title")}</Typography.Title>
      <BlueIdPortalNotice what="resources" />
      <Table<SharedMailbox> rowKey="id" size="small" pagination={false} loading={shared.isPending} dataSource={shared.data ?? []} scroll={{ x: true }}
        onRow={(s) => rowOpener(() => setSharedOpen(s))}
        columns={[
          { title: t("admin.groups.email"), dataIndex: "email" },
          { title: t("admin.groups.name"), dataIndex: "name" },
          { title: t("admin.groups.members"), render: (_, s) => s.members.length },
        ]} />

      {editing && (
        <GroupDrawer group={current} canEdit={canEdit} onClose={() => setEditing(null)} onSaved={async (id) => { await refresh(); if (editing === "new") setEditing({ id } as Group); }}
          onDelete={(g) => modal.confirm({ title: t("admin.groups.deleteConfirm", { name: g.name }), okButtonProps: { danger: true },
            onOk: () => adminApi.deleteGroup(g.id).then(() => { setEditing(null); return refresh(); }, fail) })} />
      )}
      {sharedOpen && <SharedDrawer box={shared.data?.find((s) => s.id === sharedOpen.id) ?? sharedOpen} canEdit={canEdit} onClose={() => setSharedOpen(null)} onChanged={refresh} />}
      <RoomsAdmin />
    </Space>
  );
}

/**
 * Meeting rooms (Exchange room mailboxes): a free room accepts an invitation, a taken one declines. Rooms are BlueID resource
 * accounts (name, address, capacity, location, in use: the BlueID portal, docs/13); BlueMail shows them and books them.
 */
function RoomsAdmin() {
  const { t } = useTranslation();
  const rooms = useQuery({ queryKey: ["admin-rooms"], queryFn: adminApi.rooms });
  return (
    <>
      <Typography.Title level={5}>{t("admin.rooms.title")}</Typography.Title>
      <Typography.Text type="secondary">{t("admin.rooms.hint")}</Typography.Text>
      <Table<Room> rowKey="id" size="small" pagination={false} loading={rooms.isPending} dataSource={rooms.data ?? []} scroll={{ x: true }}
        columns={[
          { title: t("admin.groups.email"), dataIndex: "email" },
          { title: t("admin.groups.name"), render: (_, r) => <span dir="auto">{r.name}</span> },
          { title: t("admin.rooms.capacity"), render: (_, r) => r.capacity ?? "" },
          { title: t("admin.rooms.location"), render: (_, r) => <span dir="auto">{r.location ?? ""}</span> },
          { title: t("admin.rooms.inUse"), render: (_, r) => (r.disabled ? <Tag>{t("admin.rooms.outOfUse")}</Tag> : <Tag color="green">{t("admin.rooms.inUse")}</Tag>) },
        ]} />
    </>
  );
}

function GroupDrawer({ group, canEdit, onClose, onSaved, onDelete }: {
  group: Group | null; canEdit: boolean; onClose: () => void; onSaved: (id: string) => Promise<void>; onDelete: (g: Group) => void;
}) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const [form] = Form.useForm<GroupForm>();
  const [member, setMember] = useState({ email: "", role: "MEMBER" });
  const fromBlueId = !!group?.fromBlueId; // name, description and people are BlueID's (docs/13 B6)
  const fail = (e: unknown) => {
    if (e instanceof ApiError && e.fieldErrors.length > 0) form.setFields(e.fieldErrors.map((f) => ({ name: f.field as keyof GroupForm, errors: [f.message] })));
    else void message.error(e instanceof ApiError ? e.title : t("errors.generic"));
  };
  // A refused member has nothing to do with the fields of the group: "email" there is the group's own address.
  const memberFail = (e: unknown) => void message.error(e instanceof ApiError ? e.title : t("errors.generic"));
  const save = async (v: GroupForm) => {
    try {
      const id = await adminApi.saveGroup(group?.id ?? null, v);
      void message.success(t("settings.saved"));
      await onSaved(id);
    } catch (e) {
      fail(e);
    }
  };

  return (
    <Drawer open width="min(720px, 100vw)" title={group?.name ?? t("admin.groups.new")} onClose={onClose}
      extra={canEdit && group && !fromBlueId && <Button danger icon={<DeleteOutlined />} onClick={() => onDelete(group)}>{t("admin.delete")}</Button>}>
      {fromBlueId && <div className="bm-notice-gap"><BlueIdPortalNotice what="groups" /></div>}
      <Form<GroupForm> form={form} layout="vertical" disabled={!canEdit} onFinish={(v) => void save(v)} key={group?.id ?? "new"}
        initialValues={group ?? { email: "", name: "", description: null, whoCanPost: "DOMAIN", allowExternal: false, moderated: false }}>
        <Form.Item name="email" label={t("admin.groups.email")} rules={[{ required: !group }]}><Input disabled={!!group} /></Form.Item>
        <Form.Item name="name" label={t("admin.groups.name")} rules={[{ required: true }]}><Input disabled={fromBlueId} /></Form.Item>
        <Form.Item name="description" label={t("admin.groups.description")}><Input.TextArea rows={2} disabled={fromBlueId} /></Form.Item>
        <Form.Item name="whoCanPost" label={t("admin.groups.whoCanPost")}>
          <Select options={["ANYONE", "DOMAIN", "MEMBERS", "MANAGERS"].map((v) => ({ value: v, label: t(`admin.groups.post.${v}`) }))} />
        </Form.Item>
        <Form.Item name="allowExternal" valuePropName="checked"><Checkbox>{t("admin.groups.allowExternal")}</Checkbox></Form.Item>
        <Form.Item name="moderated" valuePropName="checked"><Checkbox>{t("admin.groups.moderatedHint")}</Checkbox></Form.Item>
        {group?.collaboration && (
          <Form.Item name="copyToMembers" valuePropName="checked" extra={t("admin.groups.copyToMembersHint")}><Checkbox>{t("admin.groups.copyToMembers")}</Checkbox></Form.Item>
        )}
        {canEdit && <Button type="primary" htmlType="submit">{t("admin.save")}</Button>}
      </Form>
      {group && (
        <>
          <Typography.Title level={5} className="bm-settings-gap">{t("admin.groups.members")}</Typography.Title>
          {canEdit && (
            <Space.Compact className="bm-full bm-admin-add">
              <Input className="bm-member-email" placeholder={t("admin.groups.memberEmail")} aria-label={t("admin.groups.memberEmail")} value={member.email} onChange={(e) => setMember({ ...member, email: e.target.value })} />
              <Select value={member.role} onChange={(role) => setMember({ ...member, role })} aria-label={t("admin.groups.role")} className="bm-member-role"
                options={["MEMBER", "MANAGER", "OWNER"].map((v) => ({ value: v, label: t(`admin.groups.roles.${v}`) }))} />
              <Button icon={<PlusOutlined />} disabled={!member.email.trim()}
                onClick={() => void adminApi.addMember(group.id, member.email.trim(), member.role).then(() => { setMember({ email: "", role: "MEMBER" }); return onSaved(group.id); }, memberFail)}>
                {t("admin.add")}
              </Button>
            </Space.Compact>
          )}
          <Table rowKey="id" size="small" pagination={false} dataSource={group.members} scroll={{ x: true }}
            columns={[
              { title: t("admin.groups.memberEmail"), render: (_, m) => <Space>{m.email}{!m.userId && <Tag>{t("admin.groups.externalMember")}</Tag>}</Space> },
              { title: t("admin.groups.role"), render: (_, m) => t(`admin.groups.roles.${m.role}`) },
              { title: <span className="bm-visually-hidden">{t("common.actions")}</span>, render: (_, m) => canEdit && !(fromBlueId && m.userId) &&
                <Button size="small" type="text" icon={<DeleteOutlined />} aria-label={t("admin.groups.removeMember", { email: m.email })}
                  onClick={() => void adminApi.removeMember(group.id, m.id).then(() => onSaved(group.id), memberFail)} /> },
            ]} />
        </>
      )}
    </Drawer>
  );
}

function SharedDrawer({ box, canEdit, onClose, onChanged }: { box: SharedMailbox; canEdit: boolean; onClose: () => void; onChanged: () => Promise<unknown> }) {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const [userId, setUserId] = useState<string | undefined>();
  const fail = (e: unknown) => void message.error(e instanceof ApiError ? e.title : t("errors.generic"));
  // One change at a time: each sends all three rights, so a second one before the list is fresh took back the first (BUG-643).
  const [busy, once] = useOnce();
  const set = (m: { userId: string; canRead: boolean; canSendAs: boolean; canSendOnBehalf: boolean }) =>
    void once(() => adminApi.setSharedMember(box.id, m).then(onChanged, fail));
  const add = (id: string) => {
    const has = box.members.find((m) => m.userId === id); // somebody who is a member already keeps their rights
    set({ userId: id, canRead: true, canSendAs: has?.canSendAs ?? false, canSendOnBehalf: has?.canSendOnBehalf ?? false });
    setUserId(undefined);
  };

  return (
    <Drawer open width="min(720px, 100vw)" title={box.email} onClose={onClose}>
      {canEdit && (
        <Space.Compact className="bm-full bm-settings-gap">
          <UserPicker placeholder={t("admin.shared.addUser")} label={t("admin.shared.addUser")} value={userId} onChange={setUserId} />
          <Button icon={<PlusOutlined />} disabled={!userId || busy} onClick={() => userId && add(userId)}>
            {t("admin.add")}
          </Button>
        </Space.Compact>
      )}
      <Table rowKey="userId" size="small" pagination={false} dataSource={box.members} scroll={{ x: true }}
        columns={[
          { title: t("admin.groups.memberEmail"), dataIndex: "email" },
          ...(["canRead", "canSendAs", "canSendOnBehalf"] as const).map((k) => ({
            title: t(`admin.shared.${k}`),
            render: (_: unknown, m: SharedMailbox["members"][number]) =>
              <Checkbox checked={m[k]} disabled={!canEdit || busy} aria-label={`${t(`admin.shared.${k}`)} ${m.email}`} onChange={(e) => set({ ...m, [k]: e.target.checked })} />,
          })),
        ]} />
    </Drawer>
  );
}
