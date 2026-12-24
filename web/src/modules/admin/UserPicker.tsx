import { useEffect, useRef, useState } from "react";
import { Select } from "antd";
import { useQuery } from "@tanstack/react-query";
import { api } from "../../api/client";
import type { Paged } from "../../api/types";

interface PickedUser { id: string; email: string }

/**
 * Picks one person of the organisation. What is typed is asked from the server: a list of the first 200 people, searched here,
 * could never offer the others (BUG-601). Works as a form field (value and onChange).
 */
export function UserPicker({ value, onChange, id, label, placeholder }:
  { value?: string; onChange?: (userId: string | undefined) => void; id?: string; label?: string; placeholder?: string }) {
  const [search, setSearch] = useState("");
  const [picked, setPicked] = useState<PickedUser | null>(null);
  const timer = useRef<number | undefined>(undefined);
  useEffect(() => () => window.clearTimeout(timer.current), []);
  const users = useQuery({
    queryKey: ["admin-user-picker", search],
    queryFn: () => api.get<Paged<PickedUser>>(`/api/v1/admin/users?search=${encodeURIComponent(search)}&page=1&pageSize=50`),
  });
  const found = users.data?.items ?? [];
  // The person chosen stays listed while something else is searched, so the field shows the address and not the id.
  const listed = picked && picked.id === value && !found.some((u) => u.id === picked.id) ? [picked, ...found] : found;
  return (
    <Select showSearch className="bm-full" id={id} value={value} loading={users.isFetching} filterOption={false} placeholder={placeholder} aria-label={label}
      options={listed.map((u) => ({ value: u.id, label: u.email }))}
      onSearch={(text) => {
        window.clearTimeout(timer.current);
        timer.current = window.setTimeout(() => setSearch(text.trim()), 250);
      }}
      onChange={(chosen: string | undefined) => {
        setPicked(listed.find((u) => u.id === chosen) ?? null);
        onChange?.(chosen);
      }} />
  );
}
