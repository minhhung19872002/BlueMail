import type { TFunction } from "i18next";
import { ApiError } from "./client";

/** Why something failed, in the server's words (they say what to change), else that it did not work. */
export function failureText(e: unknown, t: TFunction): string {
  return (e instanceof ApiError && (e.fieldErrors[0]?.message || e.title)) || t("errors.actionFailed");
}
