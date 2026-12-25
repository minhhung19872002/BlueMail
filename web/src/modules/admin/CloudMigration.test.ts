import { describe, expect, it } from "vitest";
import type { TFunction } from "i18next";
import en from "../../i18n/locales/en.json";
import vi from "../../i18n/locales/vi.json";
import { parsePeople, reason, unreadLines } from "./CloudMigration";

describe("cloud migration people list", () => {
  it("reads source,target pairs from typed lines or a CSV with a header", () => {
    const csv = "source,target\r\nanna@contoso.com, anna@company.vn\n\"binh@contoso.com\";\"binh@company.vn\"\n\ncuong@contoso.com\tcuong@company.vn\n";
    expect(parsePeople(csv)).toEqual([
      { source: "anna@contoso.com", target: "anna@company.vn" },
      { source: "binh@contoso.com", target: "binh@company.vn" },
      { source: "cuong@contoso.com", target: "cuong@company.vn" },
    ]);
  });

  it("skips lines without two addresses", () => {
    expect(parsePeople("only@contoso.com\nname,other\n,\n")).toEqual([]);
  });
});

describe("cloud migration people list: lines left out", () => {
  it("names the lines that move nobody, not the header and not empty ones (BUG-654)", () => {
    expect(unreadLines("source,target\nanna@contoso.com,anna@company.vn\n\nbinh@contoso.com\ncuong@contoso.com,cuong company.vn\n,,\n"))
      .toEqual(["binh@contoso.com", "cuong@contoso.com,cuong company.vn"]);
    expect(unreadLines("dung,dung@company.vn")).toEqual(["dung,dung@company.vn"]);
  });
});

describe("cloud migration report reasons", () => {
  // A minimal t: looks the key up, fills {name}/{code}, falls back to defaultValue like i18next.
  const tFor = (dict: Record<string, unknown>) => ((key: string, o?: Record<string, unknown>) => {
    const v = key.split(".").reduce<unknown>((x, k) => (x as Record<string, unknown> | undefined)?.[k], dict);
    const text = typeof v === "string" ? v : (o?.defaultValue as string | undefined) ?? key;
    return text.replace(/\{(\w+)\}/g, (_, k: string) => String(o?.[k] ?? ""));
  }) as unknown as TFunction;

  it("names the source's own term for conditions, actions, folders and criteria", () => {
    const t = tFor(en);
    expect(reason(t, "condition_isMeetingRequest")).toContain("isMeetingRequest");
    expect(reason(t, "action_redirectTo")).toContain("redirectTo");
    expect(reason(t, "criteria_unbalanced")).toContain("unbalanced");
  });

  it("has a text for every reason code the server writes, in both languages", () => {
    const codes = ["folder_unknown", "rule_no_condition", "rule_no_action", "rule_has_error", "forward_not_verified", "forward_rule_off", "too_many_labels", "label_rule_off", "permanent_delete",
      "label_unknown", "to_spam", "recurrence_unsupported", "calendar_not_moved", "limit_reached"];
    for (const dict of [en, vi]) {
      const t = tFor(dict);
      for (const code of codes) expect(reason(t, code), code).not.toMatch(/\(.*_.*\)/);
    }
    expect(reason(tFor(en), "something_new")).toContain("something_new");
  });
});
