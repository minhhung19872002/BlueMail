import { render } from "@testing-library/react";
import { DatePicker } from "antd";
import dayjs from "dayjs";
import { expect, it } from "vitest";
import { startWeekOn } from "./picker";
import "./testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

const firstRow = () => [...document.querySelectorAll(".ant-picker-content tbody tr:first-child td")].map((x) => x.getAttribute("title"));

it("date pickers begin the week on the day the person chose", () => {
  for (const [day, first] of [[1, "2026-11-30"], [6, "2026-11-28"], [0, "2026-11-29"]] as const) {
    startWeekOn(day);
    const { unmount } = render(<DatePicker open value={dayjs("2026-12-24")} />);
    expect(firstRow()[0], String(day)).toBe(first);
    unmount();
  }
});
