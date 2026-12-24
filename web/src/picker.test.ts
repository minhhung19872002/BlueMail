import { describe, expect, it } from "vitest";
import dayjs from "dayjs";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { dayEnd, dayStart, fromPicker, toPicker } from "./picker";

describe("date pickers in the user's time zone (BUG-610)", () => {
  const zones = ["Asia/Ho_Chi_Minh", "America/Los_Angeles", "Pacific/Auckland"];

  it("mean the time as the page shows it, whatever the computer's zone", () => {
    const picked = dayjs("2026-12-24T08:00");
    expect(zones.map((z) => fromPicker(picked, z).toISOString())).toEqual(["2026-12-24T01:00:00.000Z", "2026-12-24T16:00:00.000Z", "2026-12-23T19:00:00.000Z"]);
    for (const z of zones) expect(toPicker(fromPicker(picked, z), z).format("YYYY-MM-DD HH:mm")).toBe("2026-12-24 08:00");
  });

  it("take whole days of that zone", () => {
    const day = dayjs("2026-12-24");
    expect([dayStart(day, "America/Los_Angeles"), dayEnd(day, "America/Los_Angeles")]).toEqual(["2026-12-24T08:00:00.000Z", "2026-12-25T07:59:59.999Z"]);
    expect(toPicker(dayEnd(day, "Pacific/Auckland"), "Pacific/Auckland").format("YYYY-MM-DD")).toBe("2026-12-24");
  });

  it("are read through these helpers by every page with a picker for times", () => {
    const files = (readdirSync(__dirname, { recursive: true }) as string[]).filter((f) => f.endsWith(".tsx") && !f.includes(".test."));
    const wrong = files.filter((f) => {
      const text = readFileSync(join(__dirname, f), "utf8");
      return (/<DatePicker showTime/.test(text) || /RangePicker/.test(text) || f.endsWith("VacationPage.tsx")) && !/from "(\.\.\/)+picker"/.test(text);
    });
    expect(wrong).toEqual([]);
  });
});
