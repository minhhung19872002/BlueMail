import { fireEvent, render, screen } from "@testing-library/react";
import { DatePicker } from "antd";
import vietnamese from "antd/locale/vi_VN";
import dayjs, { type Dayjs } from "dayjs";
import { expect, it } from "vitest";
import { dayHalfCells, pickerFormats, writeDayHalves } from "./picker";
import "./testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

/** What the field shows for 5 January 2027, 14:05, and what it reads from the typed text. */
function field(locale: string, hourCycle: "h12" | "h23" | null, time: boolean, typed: string) {
  const f = pickerFormats({ locale, hourCycle });
  let read: Dayjs | null = null;
  const { unmount } = render(<DatePicker aria-label="d" value={dayjs("2027-01-05T14:05")} showTime={time && { format: f.time }} format={time ? f.dateTime : f.date} onChange={(v) => { read = v; }} onCalendarChange={(v) => { read = v as Dayjs; }} />);
  const box = screen.getByLabelText<HTMLInputElement>("d");
  const shown = box.value;
  fireEvent.mouseDown(box);
  fireEvent.focus(box);
  fireEvent.change(box, { target: { value: typed } });
  fireEvent.keyDown(box, { key: "Enter", code: "Enter" });
  unmount();
  return [shown, (read as Dayjs | null)?.format("YYYY-MM-DD HH:mm") ?? null];
}

it("date fields show and read dates as the person's language writes them", () => {
  expect(field("vi", null, false, "28/02/2027")[0]).toBe("05/01/2027");
  expect(field("vi", null, false, "28/02/2027")[1]).toContain("2027-02-28");
  expect(field("en", null, false, "2/28/2027")[0]).toBe("01/05/2027");
  expect(field("en", null, false, "2/28/2027")[1]).toContain("2027-02-28");
  expect(field("vi", null, false, "3/2/2027")[1]).toContain("2027-02-03");
  expect(field("en", null, false, "2027-02-28")[1]).toContain("2027-02-28");
  expect(field("vi", null, true, "28/02/2027 8:30")).toEqual(["05/01/2027 14:05", "2027-02-28 08:30"]);
  expect(field("en", null, true, "02/28/2027 8:30 PM")).toEqual(["01/05/2027 2:05 PM", "2027-02-28 20:30"]);
  expect(field("en", "h23", true, "02/28/2027 20:30")).toEqual(["01/05/2027 14:05", "2027-02-28 20:30"]);
  expect([pickerFormats({ locale: "vi", hourCycle: null }).dayMonth[0], pickerFormats({ locale: "en", hourCycle: null }).dayMonth[0]]).toEqual(["DD/MM", "MM/DD"]);
}, 60_000);

it("the halves of the day are written as on the rest of the page, and read either way (BUG-1028)", () => {
  try {
    writeDayHalves("vi");
    expect(new Intl.DateTimeFormat("vi", { hour: "numeric", hourCycle: "h12" }).format(new Date(2027, 0, 5, 14))).toContain("CH");
    expect(field("vi", "h12", true, "28/02/2027 8:30 CH")).toEqual(["05/01/2027 2:05 CH", "2027-02-28 20:30"]);
    for (const [typed, read] of [["8:30 SA", "08:30"], ["8:30 ch", "20:30"], ["8:30 PM", "20:30"], ["12:00 CH", "12:00"], ["12:15 SA", "00:15"], ["11:59 CH", "23:59"], ["20:30", "20:30"]])
      expect(field("vi", "h12", true, `28/02/2027 ${typed}`)[1], typed).toBe(`2027-02-28 ${read}`);
    expect(field("vi", null, true, "28/02/2027 8:30")).toEqual(["05/01/2027 14:05", "2027-02-28 08:30"]);

    const { unmount } = render(<DatePicker open value={dayjs("2027-01-05T14:05")} showTime={{ format: "h:mm A" }}
      locale={{ ...vietnamese.DatePicker!, lang: { ...vietnamese.DatePicker!.lang, ...dayHalfCells } }} />);
    const cells = [...document.querySelectorAll(".ant-picker-time-panel-column:last-child .ant-picker-time-panel-cell-inner")].map((x) => x.textContent);
    unmount();
    expect(cells).toEqual(["SA", "CH"]);
  } finally {
    writeDayHalves("en");
  }
  expect(field("en", null, true, "02/28/2027 12:30 AM")).toEqual(["01/05/2027 2:05 PM", "2027-02-28 00:30"]);
}, 60_000);
