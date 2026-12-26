import { useEffect, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { Alert, Space, Table, Tag, Typography } from "antd";
import { useQuery } from "@tanstack/react-query";
import { BlueIdPortalNotice } from "../../auth/BlueIdPortalNotice";
import { SearchInput } from "../../SearchInput";
import { useTranslation } from "react-i18next";
import { api, ApiError } from "../../api/client";
import { type AdminUser, type Paged } from "../../api/types";
import { dateTime } from "../../format";
import { useUserFormat } from "../../session";
import { rowOpener } from "../../rowOpener";
import { UserDrawer } from "./UserAdminParts";

// People come from BlueID (docs/13): creating, suspending and deleting them happens in the BlueID portal; here the mail side
// of each person (storage, mail programs, forwarding) is managed.
export function UsersPage() {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const [search, setSearch] = useState("");
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(50);
  // ?user=<id> opens that person (the admin center links here: BlueAdmin contract 12, docs/00 D42).
  const [params, setParams] = useSearchParams();
  const [openUser, setOpenUserState] = useState<string | null>(() => params.get("user"));
  const setOpenUser = (id: string | null) => {
    setOpenUserState(id);
    if (id === null && (params.has("user") || params.has("sub"))) {
      params.delete("user");
      params.delete("sub");
      setParams(params, { replace: true });
    }
  };
  // ?sub=<BlueID sub>: the admin center's user_settings link names people by sub; the server knows their BlueMail id.
  const sub = params.get("sub");
  const [unknownSub, setUnknownSub] = useState(false);
  useEffect(() => {
    setUnknownSub(false);
    if (!sub) return;
    let alive = true;
    api.get<string>(`/api/v1/admin/users/by-sub/${encodeURIComponent(sub)}`).then((id) => { if (alive) setOpenUserState(id); },
      // The link showed the list and said nothing (BUG-738); what else can go wrong is told by the page as usual.
      (e: unknown) => { if (e instanceof ApiError && e.status === 404) { if (alive) setUnknownSub(true); } else throw e; });
    return () => { alive = false; };
  }, [sub]);

  const users = useQuery({
    queryKey: ["admin-users", search, page, pageSize],
    queryFn: () =>
      api.get<Paged<AdminUser>>(`/api/v1/admin/users?search=${encodeURIComponent(search)}&page=${page}&pageSize=${pageSize}`),
  });

  return (
    <section aria-labelledby="users-title">
      <Space style={{ inlineSize: "100%", justifyContent: "space-between" }} wrap>
        <Typography.Title level={4} id="users-title">{t("adminUsers.title")}</Typography.Title>
        <SearchInput
          placeholder={t("adminUsers.search")}
          aria-label={t("adminUsers.search")}
          onSearch={(v) => {
            setPage(1);
            setSearch(v);
          }}
        />
      </Space>
      <BlueIdPortalNotice what="people" />
      {unknownSub && <Alert className="bm-banner" type="warning" showIcon closable message={t("adminUsers.unknownPerson")} />}
      <Table<AdminUser>
        rowKey="id"
        loading={users.isPending}
        dataSource={users.data?.items ?? []}
        scroll={{ x: true }}
        onRow={(u) => rowOpener(() => setOpenUser(u.id))}
        pagination={{
          current: page,
          pageSize,
          total: users.data?.total ?? 0,
          showTotal: (total, range) => t("common.rangeOfTotal", { from: range[0], to: range[1], total }),
          onChange: (p, s) => {
            setPage(p);
            setPageSize(s);
          },
        }}
        columns={[
          { title: t("adminUsers.name"), render: (_, u) => <span dir="auto">{u.displayName}</span> },
          { title: t("adminUsers.email"), dataIndex: "email" },
          {
            title: t("adminUsers.status"),
            render: (_, u) => (
              <Space>
                <Tag color={u.status === "ACTIVE" ? "success" : "warning"}>{t(`userStatus.${u.status}`)}</Tag>
                {u.isTenantAdmin && <Tag>{t("adminUsers.admin")}</Tag>}
              </Space>
            ),
          },
          { title: t("adminUsers.lastLogin"), render: (_, u) => (u.lastLoginAt ? dateTime(u.lastLoginAt, fmt) : t("adminUsers.never")) },
        ]}
      />
      {openUser && <UserDrawer id={openUser} onClose={() => setOpenUser(null)} />}
    </section>
  );
}
