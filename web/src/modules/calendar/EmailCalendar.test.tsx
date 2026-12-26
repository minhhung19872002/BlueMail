import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import * as uploads from "../../api/uploads";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { useCompose } from "../compose/composeStore";
import { calendarApi } from "./calendarApi";
import { EmailCalendar } from "./EmailCalendar";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); });

it("says so when the calendar cannot be uploaded for a while, and can be given up", async () => {
  vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"], shouldAdvanceTime: true });
  vi.spyOn(calendarApi, "list").mockResolvedValue([]);
  vi.spyOn(api, "blob").mockResolvedValue(new Blob(["x"]));
  const abort = vi.fn();
  let on: Parameters<typeof uploads.uploadFile>[1] | null = null;
  vi.spyOn(uploads, "uploadFile").mockImplementation((_, x) => { on = x; return { abort }; });
  const me = { displayName: "An", email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null } as unknown as Me;
  render(<App><MeContext.Provider value={me}><EmailCalendar tz="UTC" /></MeContext.Provider></App>);
  fireEvent.click(screen.getByRole("button", { name: new RegExp(en.calendar.email.button) }));
  fireEvent.click(await screen.findByRole("button", { name: en.calendar.email.create }));
  await waitFor(() => expect(on).not.toBeNull());
  expect(screen.queryByText(en.calendar.email.slow)).toBeNull();
  act(() => { vi.advanceTimersByTime(6000); });
  await screen.findByText(en.calendar.email.slow);
  fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
  await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
  expect(abort).toHaveBeenCalled();
  await act(async () => { on!.done("u1"); await Promise.resolve(); });
  expect(useCompose.getState().windows).toHaveLength(0);
  expect(document.querySelector(".ant-message-error")).toBeNull();
}, 30_000);
