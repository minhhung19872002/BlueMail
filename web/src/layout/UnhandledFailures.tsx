import { useEffect } from "react";
import { App } from "antd";
import { useTranslation } from "react-i18next";
import { ApiError } from "../api/client";
import { failureText } from "../api/failure";

/** What `fetch` throws when the server cannot be reached (Chrome and Edge, Firefox, Safari). */
const unreachable = (e: unknown) => e instanceof TypeError && /^failed to fetch$|^networkerror|^load failed$/i.test(e.message);

/**
 * Says so when something the person asked for was refused and nothing on the page dealt with it: "Cancel schedule" or "Revoke
 * access" did nothing then, and the message went out all the same (BUG-602). Work in the background handles its own failures.
 */
export function UnhandledFailures() {
  const { t } = useTranslation();
  const { message } = App.useApp();
  useEffect(() => {
    const on = (event: PromiseRejectionEvent) => {
      const e: unknown = event.reason;
      if (!(e instanceof ApiError) && !unreachable(e)) return; // a mistake in the page: the console has it
      if (e instanceof ApiError && e.status === 401) return; // on the way to the sign-in page
      void message.error({ key: "unhandled-failure", content: failureText(e, t) });
    };
    window.addEventListener("unhandledrejection", on);
    return () => window.removeEventListener("unhandledrejection", on);
  }, [message, t]);
  return null;
}
