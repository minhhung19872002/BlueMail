import { Alert, Button, Tooltip } from "antd";
import { LockOutlined, SafetyCertificateOutlined } from "@ant-design/icons";
import { useQuery } from "@tanstack/react-query";
import { useTranslation } from "react-i18next";
import { smimeApi, smimeKey } from "../settings/EmailSecurity";
import { useSettings } from "../settings/settingsApi";
import type { DraftState } from "./composeApi";

// Outlook's "Sign" and "Encrypt" buttons (S/MIME, docs/00 D44): the message's own choice, else the person's "always" settings.

/** What this message does: its own choice, else the settings. */
export function useSmimeChoice(state: DraftState) {
  const settings = useSettings();
  const q = useQuery({ queryKey: smimeKey, queryFn: smimeApi.get, staleTime: 60_000 });
  const available = !!q.data?.enabled && (q.data?.identities.length ?? 0) > 0;
  return {
    available,
    sign: available && (state.smimeSign ?? settings?.smimeSignAll ?? false),
    encrypt: available && (state.smimeEncrypt ?? settings?.smimeEncryptAll ?? false),
  };
}

export function SmimeButtons({ state, patch }: { state: DraftState; patch: (p: Partial<DraftState>) => void }) {
  const { t } = useTranslation();
  const { available, sign, encrypt } = useSmimeChoice(state);
  if (!available) return null;
  return (
    <>
      <Tooltip title={t("smime.compose.signHelp")}>
        <Button type={sign ? "link" : "text"} icon={<SafetyCertificateOutlined />} aria-pressed={sign} aria-label={t("smime.compose.sign")}
          onClick={() => patch({ smimeSign: !sign })} data-testid="smime-sign" />
      </Tooltip>
      <Tooltip title={t("smime.compose.encryptHelp")}>
        <Button type={encrypt ? "link" : "text"} icon={<LockOutlined />} aria-pressed={encrypt} aria-label={t("smime.compose.encrypt")}
          onClick={() => patch({ smimeEncrypt: !encrypt })} data-testid="smime-encrypt" />
      </Tooltip>
    </>
  );
}

/** Outlook warns before sending encrypted mail to people whose certificate it does not have. */
export function SmimeRecipientsWarning({ state }: { state: DraftState }) {
  const { t } = useTranslation();
  const { encrypt } = useSmimeChoice(state);
  const addresses = [...state.to, ...state.cc, ...state.bcc].map((r) => r.address.trim().toLowerCase()).filter((a) => a.includes("@"));
  const key = [...new Set(addresses)].sort();
  const q = useQuery({
    queryKey: ["smime-recipients", ...key],
    queryFn: () => smimeApi.recipients(key),
    enabled: encrypt && key.length > 0,
    staleTime: 30_000,
  });
  const missing = encrypt ? (q.data ?? []).filter((r) => !r.canEncrypt).map((r) => r.address) : [];
  if (missing.length === 0) return null;
  return <Alert className="bm-compose-alert" type="warning" showIcon message={t("smime.compose.noCertificate", { addresses: missing.join(", ") })} />;
}
