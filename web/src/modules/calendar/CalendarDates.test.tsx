import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterAll, afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { CalendarPage } from "./CalendarPage";
import { CalendarReminders } from "./CalendarReminders";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;
HTMLElement.prototype.scrollTo ??= () => undefined;

// A computer in Berlin: summer time begins there on 28 March 2027.
const zone = process.env.TZ;
process.env.TZ = "Europe/Berlin";
afterAll(() => { process.env.TZ = zone; });
afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); sessionStorage.clear(); });

const base = { id: "e1", uid: "e1", summary: "Audit", location: null, description: null, start: "2027-03-27T00:00:00Z", end: "2027-03-30T00:00:00Z", allDay: true, timeZone: "Europe/Berlin",
  recurrenceRule: null, recurring: false, isOrganizer: true, organizerEmail: null, organizerName: null, attendees: [], myResponse: null, status: "CONFIRMED", reminderMinutes: null as number | null,
  color: "blue", showAs: "BUSY", private: false };

function open(more: Partial<typeof base>, now = "2027-03-15T09:20:00Z", page = <CalendarPage />) {
  vi.useFakeTimers({ toFake: ["Date"], now: new Date(now) });
  const event = { ...base, ...more };
  vi.spyOn(api, "get").mockImplementation((async (path: string) => path === "/api/v1/me/settings" ? null
    : path.includes("/shares") ? { mine: [], withMe: [] } : /\/calendar\/events/.test(path) ? [event] : []) as typeof api.get);
  const send = vi.fn(async () => event);
  vi.spyOn(api, "put").mockImplementation(send as unknown as typeof api.put);
  vi.spyOn(api, "post").mockImplementation(send as unknown as typeof api.post);
  const me = { email: "me@x.test", locale: "en-GB", timeZone: "Europe/Berlin", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
  render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}>{page}</MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  return send as unknown as { mock: { calls: [string, { start: string; end: string; allDay: boolean }][] } };
}

async function details() {
  fireEvent.click(await screen.findByText(en.calendar.views.month));
  await waitFor(() => expect(document.querySelector(".bm-cal-chip")).not.toBeNull());
  fireEvent.click(document.querySelector<HTMLElement>(".bm-cal-chip")!);
  await screen.findByText(en.calendar.edit);
}
const input = (label: string) => screen.getByLabelText<HTMLInputElement>(label);
const pick = (label: string, value: string) => {
  fireEvent.mouseDown(input(label));
  fireEvent.change(input(label), { target: { value } });
  fireEvent.keyDown(input(label), { key: "Enter", keyCode: 13 });
};

describe("an event of several days", () => {
  it("shows its last day too", async () => {
    open({});
    await details();
    expect(document.querySelector(".ant-modal-body")!.textContent).toMatch(/27 March 2027 – .*29 March 2027/);
  }, 30_000);

  it("shows the day it ends, at a time", async () => {
    open({ allDay: false, start: "2027-03-16T08:00:00Z", end: "2027-03-18T16:00:00Z" });
    await details();
    expect(document.querySelector(".ant-modal-body")!.textContent).toMatch(/16 March 2027.*09:00 – .*18 March 2027.*17:00/);
  }, 30_000);

  it("keeps its length when it moves over the change to summer time", async () => {
    open({ start: "2027-03-27T00:00:00Z", end: "2027-03-30T00:00:00Z" });
    await details();
    fireEvent.click(screen.getByText(en.calendar.edit));
    await screen.findByLabelText(en.calendar.fields.start);
    pick(en.calendar.fields.start, "2027-04-10");
    await waitFor(() => expect(input(en.calendar.fields.start).value).toBe("2027-04-10"));
    expect(input(en.calendar.fields.end).value).toBe("2027-04-12");
  }, 30_000);
});

describe("an all-day event that gets a time", () => {
  it("can be saved: it begins with the work day and still ends on its last day", async () => {
    const put = open({});
    await details();
    fireEvent.click(screen.getByText(en.calendar.edit));
    await screen.findByLabelText(en.calendar.fields.start);
    fireEvent.click(screen.getAllByRole("switch")[0]!);
    fireEvent.click(screen.getByText(en.calendar.save));
    await waitFor(() => expect(put.mock.calls).toHaveLength(1));
    expect(put.mock.calls[0]![1]).toMatchObject({ allDay: false, start: "2027-03-27T07:00:00.000Z", end: "2027-03-29T06:30:00.000Z" });
  }, 30_000);
});

describe("New event", () => {
  it("is on the day that is open, not today", async () => {
    open({});
    fireEvent.click(await screen.findByText(en.calendar.views.day));
    for (let i = 0; i < 5; i++) fireEvent.click(screen.getByLabelText(en.calendar.next));
    fireEvent.click(screen.getByText(en.calendar.newEvent));
    expect((await screen.findByLabelText<HTMLInputElement>(en.calendar.fields.start)).value).toBe("2027-03-20 11:00");
  }, 30_000);

  it("is today when today is in view", async () => {
    open({});
    fireEvent.click(await screen.findByText(en.calendar.views.month));
    fireEvent.click(screen.getByText(en.calendar.newEvent));
    expect((await screen.findByLabelText<HTMLInputElement>(en.calendar.fields.start)).value).toBe("2027-03-15 11:00");
  }, 30_000);
});

describe("a reminder", () => {
  it.each([["the day before says which day", "2027-03-16T09:15:00Z", /Starts at .*16 Mar.*10:15/], ["today says the time", "2027-03-15T09:30:00Z", /Starts at 10:30/]])("%s", async (_, start, text) => {
    open({ allDay: false, start, end: "2027-03-16T11:00:00Z", reminderMinutes: 1440 }, undefined, <CalendarReminders />);
    expect(await screen.findByText(text)).toBeTruthy();
  }, 30_000);
});
