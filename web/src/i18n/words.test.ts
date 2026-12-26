import { expect, it } from "vitest";
import i18n from "./index";
import vi from "./locales/vi.json";

it("quick steps have a Vietnamese name", () => {
  expect(JSON.stringify(vi.quickSteps)).not.toMatch(/quick step/i);
});

it("long reminders are said in hours and days", () => {
  const say = (lng: string) => [0, 5, 60, 120, 1440].map((count) => i18n.t("calendar.reminder.before", { count, lng }));
  expect(say("en")).toEqual(["At the start", "5 minutes before", "1 hour before", "2 hours before", "1 day before"]);
  expect(say("vi")).toEqual(["Lúc bắt đầu", "Trước 5 phút", "Trước 1 giờ", "Trước 2 giờ", "Trước 1 ngày"]);
});
