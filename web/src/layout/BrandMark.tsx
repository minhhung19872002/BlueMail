import { useEffect, useState } from "react";
import { MailOutlined } from "@ant-design/icons";
import { api } from "../api/client";
import { parseBranding, textOn } from "./branding";

/** The mark at the top of the app: the organisation's logo when it has one (loaded through the API), else the mail icon in its colour. */
export function BrandMark({ branding }: { branding: string | undefined }) {
  const { logoUrl, accentColor } = parseBranding(branding);
  const [logo, setLogo] = useState<string>();
  useEffect(() => {
    if (!logoUrl) return;
    let url: string | undefined;
    let alive = true;
    api.blob("/api/v1/me/brand-logo").then((b) => {
      if (!alive) return;
      url = URL.createObjectURL(b);
      setLogo(url);
    }, () => setLogo(undefined)); // no logo: the icon stays
    return () => {
      alive = false;
      if (url) URL.revokeObjectURL(url);
      setLogo(undefined);
    };
  }, [logoUrl]);
  if (logo) return <img className="bm-brand-logo" src={logo} alt="" />;
  const style = accentColor ? { background: accentColor, color: textOn(accentColor) } : undefined;
  return <span className="bm-brand-mark" aria-hidden style={style}><MailOutlined /></span>;
}
