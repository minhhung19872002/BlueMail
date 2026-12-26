import { afterAll, describe, expect, it } from "vitest";
import i18n from ".";

describe("amounts inside texts", () => {
  afterAll(() => i18n.changeLanguage("en"));

  it("are written as the language does: a mailbox list said \"1–50 of 1200\"", async () => {
    await i18n.changeLanguage("en");
    expect(i18n.t("common.rangeOfTotal", { from: 1001, to: 1050, total: 12345 })).toBe("1,001–1,050 of 12,345");
    expect(i18n.t("import.countsValue", { imported: 12000, skipped: 0, failed: 3 })).toContain("12,000 imported");
    await i18n.changeLanguage("vi");
    expect(i18n.t("common.rangeOfTotal", { from: 1001, to: 1050, total: 12345 })).toBe("1.001–1.050 trên 12.345");
  });

  it("are singular for one in English", async () => {
    await i18n.changeLanguage("en");
    expect(i18n.t("import.testOk", { folders: 1, messages: 1 })).toBe("Signed in: 1 folder, 1 message.");
    expect(i18n.t("admin.locks.statsValue", { sent: 100, bounces: 1, complaints: 1 })).toBe("100 sent, 1 hard bounce, 1 complaint");
    expect(i18n.t("mail.sweep.done", { count: 1, address: "a@x.test" })).toBe("Moved 1 conversation from a@x.test to Trash.");
    expect(i18n.t("compliance.actions.DELETE_AFTER", { days: 1 })).toBe("Delete after 1 day");
    expect(i18n.t("compliance.actions.KEEP_MIN", { days: 365 })).toBe("Keep at least 365 days");
  });
});
