import { Alert, Descriptions, Popover, Button } from "antd";
import { LockOutlined, SafetyCertificateOutlined, WarningOutlined } from "@ant-design/icons";
import { useTranslation } from "react-i18next";
import type { Attachment, SmimeSummary } from "../../api/types";
import { dateTime } from "../../format";
import { useUserFormat } from "../../session";
import { commonName } from "../settings/EmailSecurity";

// Outlook's S/MIME info bars (docs/00 D44): "Signed by …", "Encrypted", and the reason when a signature does not hold.

/** The S/MIME layer's own parts (signature, encrypted body) are not attachments for the reader. */
export const isSmimePart = (a: Attachment) =>
  /^application\/(x-)?pkcs7-(signature|mime)/i.test(a.contentType) || /^smime\.p7[ms]$/i.test(a.fileName ?? "");

export function SmimeBanner({ s }: { s: SmimeSummary }) {
  const { t } = useTranslation();
  const fmt = useUserFormat();
  const who = s.signerSubject ? commonName(s.signerSubject) : (s.signerAddresses[0] ?? "");
  const details = s.isSigned && (
    <Descriptions size="small" column={1} className="bm-smime-details" items={[
      { key: "signer", label: t("smime.read.signer"), children: [who, ...s.signerAddresses.filter((a) => a !== who)].join(" · ") },
      ...(s.signerIssuer ? [{ key: "issuer", label: t("smime.issuer"), children: commonName(s.signerIssuer) }] : []),
      ...(s.signedAt ? [{ key: "at", label: t("smime.read.signedAt"), children: dateTime(s.signedAt, fmt) }] : []),
      ...(s.certificateNotAfter ? [{ key: "until", label: t("smime.validUntil"), children: dateTime(s.certificateNotAfter, fmt) }] : []),
      ...(s.detail ? [{ key: "detail", label: "", children: s.detail }] : []),
    ]} />
  );
  const action = details ? (
    <Popover trigger="click" content={details}><Button size="small" type="link">{t("smime.read.details")}</Button></Popover>
  ) : undefined;
  return (
    <div data-testid="smime-banner">
      {s.error && (
        <Alert className="bm-banner" type="error" showIcon icon={<WarningOutlined />}
          message={t(s.error === "no_key" ? "smime.read.error.no_key" : "smime.read.error.other")} />
      )}
      {s.isEncrypted && !s.error && <Alert className="bm-banner" type="info" showIcon icon={<LockOutlined />} message={t("smime.read.encrypted")} />}
      {s.isSigned && s.status && (
        <Alert className="bm-banner" showIcon action={action}
          type={s.status === "Valid" ? "success" : s.status === "RevocationUnknown" || s.status === "Untrusted" ? "warning" : "error"}
          icon={s.status === "Valid" ? <SafetyCertificateOutlined /> : <WarningOutlined />}
          message={t(`smime.read.status.${s.status}`, { who })} />
      )}
    </div>
  );
}
