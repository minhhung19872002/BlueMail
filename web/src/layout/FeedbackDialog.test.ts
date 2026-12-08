import { describe, expect, it } from "vitest";
import en from "../i18n/locales/en.json";
import vi from "../i18n/locales/vi.json";
import { areaOf, feedbackAreas, feedbackKinds } from "./FeedbackDialog";

describe("feedback dialog", () => {
  it("starts on the area of the page the person is on", () => {
    expect(areaOf("/mail/inbox")).toBe("mail");
    expect(areaOf("/calendar/week")).toBe("calendar");
    expect(areaOf("/contacts")).toBe("contacts");
    expect(areaOf("/tasks")).toBe("tasks");
    expect(areaOf("/settings/storage")).toBe("settings");
    expect(areaOf("/admin/users")).toBe("other");
  });

  it("names every kind and area in both languages, the same areas the server accepts", () => {
    // Server: FeedbackAreas.All in Features/Me/Feedback.cs.
    expect([...feedbackAreas]).toEqual(["mail", "compose", "calendar", "contacts", "tasks", "search", "attachments", "settings", "other"]);
    for (const strings of [en, vi]) {
      for (const k of feedbackKinds) expect(strings.feedback.kinds[k]).toBeTruthy();
      for (const a of feedbackAreas) expect(strings.feedback.areas[a]).toBeTruthy();
    }
  });
});
