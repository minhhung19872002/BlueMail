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
});
