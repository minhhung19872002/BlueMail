import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import type { Me } from "../../api/types";
import { MeContext } from "../../session";
import { RepeatEditor, useRepeatLabel } from "./RepeatEditor";
import { formatRepeat, type RepeatRule } from "./tasksApi";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

describe("RepeatEditor", () => {
  it("saves the week day it shows after 'regenerate' was ticked and unticked (BUG-760)", () => {
    const ok = vi.fn<(r: RepeatRule) => void>();
    render(<MeContext.Provider value={{ locale: "en", hourCycle: null } as unknown as Me}><RepeatEditor regenerate initial={{ unit: "MONTHLY", interval: 1, days: [2], nth: 2, until: null }} onOk={ok} onCancel={() => undefined} /></MeContext.Provider>);
    const regenerate = screen.getAllByRole("checkbox")[0]!;
    fireEvent.click(regenerate);
    fireEvent.click(regenerate);
    const byWeekday = screen.getAllByRole("checkbox")[1] as HTMLInputElement;
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-footer .ant-btn-primary")!);
    // What is on the screen is what is saved: a week day of the month, or the day number.
    expect(formatRepeat(ok.mock.calls[0]![0])).toBe(byWeekday.checked ? "MONTHLY;BYDAY=2TU" : "MONTHLY");
    expect(byWeekday.checked).toBe(true);
  }, 30_000);
});

function Label({ rule }: { rule: string }) {
  return <p>{useRepeatLabel()(rule)}</p>;
}

describe("useRepeatLabel", () => {
  it("writes the last day as the person writes dates, the same day in every time zone (BUG-1014)", () => {
    for (const timeZone of ["America/Los_Angeles", "Asia/Ho_Chi_Minh"]) {
      const view = render(<MeContext.Provider value={{ locale: "en", timeZone, hourCycle: null } as unknown as Me}><Label rule="WEEKLY;INTERVAL=2;BYDAY=MO,FR;UNTIL=2026-12-18" /></MeContext.Provider>);
      expect(view.container.textContent).toContain("until Dec 18, 2026");
      view.unmount();
    }
  });
});
