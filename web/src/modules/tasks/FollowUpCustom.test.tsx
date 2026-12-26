import { fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Me } from "../../api/types";
import { MeContext } from "../../session";
import { FollowUpCustom } from "./FollowUpCustom";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.useRealTimers());

describe("FollowUpCustom", () => {
  it("starts afresh each time: not with the dates chosen for another message, nor with yesterday's 'tomorrow' (BUG-761)", () => {
    vi.useFakeTimers({ toFake: ["Date"], now: new Date("2026-12-26T09:00:00Z") });
    const me = { locale: "en", timeZone: "UTC", hourCycle: null } as unknown as Me;
    const ui = (open: boolean) => <MeContext.Provider value={me}><FollowUpCustom open={open} onCancel={() => undefined} onOk={() => undefined} /></MeContext.Provider>;
    const due = () => screen.getByLabelText<HTMLInputElement>("Due date").value;
    const remind = () => screen.getByLabelText<HTMLInputElement>("Remind me").value;
    const view = render(ui(true));
    expect(due()).toBe("12/27/2026");
    fireEvent.mouseDown(screen.getByLabelText("Remind me"));
    fireEvent.change(screen.getByLabelText("Remind me"), { target: { value: "2026-12-30 10:00" } });
    fireEvent.click(document.querySelector<HTMLElement>(".ant-picker-ok button")!);
    expect(remind()).toBe("12/30/2026 10:00 AM");

    view.rerender(ui(false));
    vi.setSystemTime(new Date("2026-12-27T09:00:00Z"));
    view.rerender(ui(true));
    expect(remind()).toBe("");
    expect(due()).toBe("12/28/2026");
  }, 30_000);
});
