import { describe, expect, it } from "vitest";
import { matchesTimeZone, timeZoneOptions } from "./timeZones";

describe("time zones to choose from (BUG-727)", () => {
  it("are found by the city's name of today, and UTC is among them", () => {
    const found = (typed: string) => timeZoneOptions().filter((o) => matchesTimeZone(typed, o)).map((o) => o.value);
    expect(found("ho chi minh")).toEqual(["Asia/Ho_Chi_Minh"]);
    expect(found("Ho_Chi_Minh")).toEqual(["Asia/Ho_Chi_Minh"]);
    expect(found("kolkata")).toEqual(["Asia/Kolkata"]);
    expect(found("saigon")).toEqual([]);
    expect(found("utc")).toEqual(["UTC"]);
  });

  it("are each listed once and known to the browser", () => {
    const values = timeZoneOptions().map((o) => o.value);
    expect(new Set(values).size).toBe(values.length);
    for (const timeZone of values) expect(() => new Intl.DateTimeFormat("en", { timeZone })).not.toThrow();
  });
});
