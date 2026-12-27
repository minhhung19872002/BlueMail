import { useEffect, useState } from "react";
import { Alert, App, Button } from "antd";
import { CloseOutlined } from "@ant-design/icons";
import { useTranslation } from "react-i18next";
import { api } from "../api/client";

export const surveyApi = {
  ask: () => api.post<{ ask: boolean }>("/api/v1/me/survey/ask", {}),
  answer: (score: number) => api.post("/api/v1/me/survey", { score }),
};

/** Not while somebody is on their way to their mail. */
export const AskAfter = 5 * 60_000;

/**
 * "Would you recommend BlueMail?" (P-MAIL-28), as Microsoft 365 asks: the server says yes at most once in 90 days, and never where the
 * organisation turned it off. A line at the top that takes no focus; closing it is an answer too.
 */
export function SurveyBar() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  const [open, setOpen] = useState(false);

  useEffect(() => {
    let timer = 0;
    let gone = false;
    const ask = () => {
      if (gone) return;
      // Asked in a tab nobody looks at, the question would be spent for 90 days.
      if (document.visibilityState !== "visible") { timer = window.setTimeout(ask, 60_000); return; }
      surveyApi.ask().then((r) => { if (!gone) setOpen(r.ask); }, () => undefined);
    };
    timer = window.setTimeout(ask, AskAfter);
    return () => { gone = true; window.clearTimeout(timer); };
  }, []);

  if (!open) return null;
  const answer = (score: number) => {
    setOpen(false);
    surveyApi.answer(score).then(() => { message.success(t("survey.thanks")); }, () => undefined); // not worth an error in somebody's way
  };
  return (
    <Alert className="bm-banner bm-org-message" type="info" showIcon role="status" message={t("survey.question")}
      closable={{ closeIcon: <CloseOutlined />, "aria-label": t("common.close") }} onClose={() => setOpen(false)}
      description={<>
        <div className="bm-survey" role="group" aria-label={t("survey.question")}>
          {Array.from({ length: 11 }, (_, n) => <Button key={n} aria-label={t("survey.score", { n })} onClick={() => answer(n)}>{n}</Button>)}
        </div>
        {t("survey.scale")}
      </>} />
  );
}
