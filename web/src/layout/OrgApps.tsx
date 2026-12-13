import { useEffect, useState } from "react";
import { Button, Popover } from "antd";
import { AppstoreOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { api } from "../api/client";
import { useMe } from "../session";

/** A custom app tile of the organisation (P-MAIL-18, BlueAdmin contract 2.5); its icon comes through BlueMail. */
export interface LauncherTile {
  id: string;
  name: string;
  url: string;
  description: string | null;
  hasIcon: boolean;
}

export const orgAppsApi = {
  tiles: () => api.get<{ items: LauncherTile[] }>("/api/v1/me/launcher-tiles").then((r) => r.items),
};

/**
 * The organisation's tiles, or none: the server answers an empty list whenever BlueAdmin cannot give them, and a failed call
 * (offline, server away) also gives none. Kept an hour like the server does.
 */
export function useOrgApps(): LauncherTile[] {
  const me = useMe();
  const q = useQuery({
    queryKey: ["me", "launcher-tiles"],
    queryFn: orgAppsApi.tiles,
    enabled: me.launcherTiles === true,
    staleTime: 60 * 60 * 1000,
    retry: false,
  });
  return q.data ?? [];
}

/** The tile's icon, or its initial when it has none or the icon does not load. */
export function TileIcon({ tile }: { tile: LauncherTile }) {
  const [src, setSrc] = useState<string>();
  useEffect(() => {
    if (!tile.hasIcon) return;
    let url: string | undefined;
    let alive = true;
    api.blob(`/api/v1/me/launcher-tiles/${encodeURIComponent(tile.id)}/icon`).then((b) => {
      if (!alive) return;
      url = URL.createObjectURL(b);
      setSrc(url);
    }, () => setSrc(undefined));
    return () => {
      alive = false;
      if (url) URL.revokeObjectURL(url);
      setSrc(undefined);
    };
  }, [tile.id, tile.hasIcon]);
  if (src) return <img className="bm-tile-icon" src={src} alt="" />;
  return <span className="bm-tile-icon bm-tile-initial" aria-hidden>{[...tile.name.trim()][0]?.toLocaleUpperCase() ?? "?"}</span>;
}

/** The tiles as links; each opens in a new tab without giving the other site a handle on this one. */
export function OrgAppsList({ tiles }: { tiles: LauncherTile[] }) {
  const { t } = useTranslation();
  return (
    <ul className="bm-org-apps" aria-label={t("nav.orgApps")}>
      {tiles.map((tile) => (
        <li key={tile.id}>
          <a href={tile.url} target="_blank" rel="noopener noreferrer" title={tile.description ?? undefined}>
            <TileIcon tile={tile} />
            <span className="bm-org-app-name">{tile.name}</span>
          </a>
        </li>
      ))}
    </ul>
  );
}

/** "Your organisation's apps" at the end of the app rail (wide screens); nothing when the organisation has no tiles. */
export function OrgAppsButton() {
  const { t } = useTranslation();
  const tiles = useOrgApps();
  if (tiles.length === 0) return null;
  return (
    <Popover placement="rightTop" trigger="click" title={t("nav.orgApps")} content={<OrgAppsList tiles={tiles} />}>
      <Button type="text" icon={<AppstoreOutlined />} aria-label={t("nav.orgApps")} title={t("nav.orgApps")} className="bm-org-apps-btn" />
    </Popover>
  );
}
