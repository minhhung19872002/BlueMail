import { useState } from "react";
import { fireEvent, render, screen, within } from "@testing-library/react";
import dayjs from "dayjs";
import { expect, it, vi } from "vitest";
import type { Me } from "../../api/types";
import { MeContext } from "../../session";
import { CalendarList, MiniMonth } from "./CalendarSidePane";
import { visibleDays } from "./calendarView";
import "../../i18n";
import "../../testCleanup";

const tz = "Europe/Copenhagen";
const me = { email: "me@x.test", locale: "en", timeZone: tz, hourCycle: null, weekStart: 1, permissions: [] } as unknown as Me;

function Month({ start, went }: { start: string; went?: (d: string) => void }) {
  const [anchor, setAnchor] = useState(() => dayjs.tz(start + "T12:00", tz));
  return (
    <MeContext.Provider value={me}>
      <MiniMonth anchor={anchor} inView={visibleDays("week", anchor, 1)} weekStart={1} tz={tz} onDay={(d) => { went?.(d.format("YYYY-MM-DD")); setAnchor(d.hour(12)); }} />
    </MeContext.Provider>
  );
}

const day = (key: string) => document.querySelector<HTMLElement>(`[data-day="${key}"]`)!;

it("the small month marks the days in view, turns its pages alone and goes to the day clicked", () => {
  const went = vi.fn();
  render(<Month start="2027-03-10" went={went} />);
  expect(screen.getByText("March 2027")).toBeTruthy();
  expect([...document.querySelectorAll(".bm-mini-shown")].map((e) => (e as HTMLElement).dataset.day)).toEqual(
    ["2027-03-08", "2027-03-09", "2027-03-10", "2027-03-11", "2027-03-12", "2027-03-13", "2027-03-14"]);
  fireEvent.click(screen.getByLabelText("Next month"));
  expect(screen.getByText("April 2027")).toBeTruthy();
  expect(went).not.toHaveBeenCalled();
  fireEvent.click(day("2027-05-01")); // of the month after, at the end of the page
  expect(went).toHaveBeenCalledWith("2027-05-01");
  expect(screen.getByText("May 2027")).toBeTruthy();
});

it("the arrows go from day to day, also over the change to summer time and into the next month", () => {
  render(<Month start="2027-03-27" />);
  expect(document.querySelectorAll('.bm-mini-day[tabindex="0"]')).toHaveLength(1);
  day("2027-03-27").focus();
  for (const [key, to] of [["ArrowRight", "2027-03-28"], ["ArrowRight", "2027-03-29"], ["ArrowDown", "2027-04-05"], ["ArrowUp", "2027-03-29"], ["ArrowLeft", "2027-03-28"]] as const) {
    fireEvent.keyDown(document.activeElement!, { key });
    expect((document.activeElement as HTMLElement).dataset.day).toBe(to);
  }
});

it("a calendar is shown and hidden by its box", () => {
  const change = vi.fn();
  render(<CalendarList title="Others" entries={[{ id: "a", name: "An", color: "red" }, { id: "b", name: "Binh", color: "blue" }]} shown={["a"]} onChange={change} />);
  const list = within(screen.getByRole("group", { name: "Others" }));
  fireEvent.click(list.getByRole("checkbox", { name: "Binh" }));
  expect(change).toHaveBeenLastCalledWith(["a", "b"]);
  fireEvent.click(list.getByRole("checkbox", { name: "An" }));
  expect(change).toHaveBeenLastCalledWith([]);
});
