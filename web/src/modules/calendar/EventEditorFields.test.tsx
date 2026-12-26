import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { CalendarPage } from "./CalendarPage";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;
Element.prototype.scrollTo ??= () => undefined;

afterEach(() => vi.restoreAllMocks());

async function newEvent() {
  vi.spyOn(api, "get").mockImplementation((async (path: string) => (path === "/api/v1/me/settings" ? new Promise(() => undefined) : path.includes("/shares") ? { mine: [], withMe: [] }
    : path.includes("/suggest?q=th") ? [{ name: "Thao Nguyen", address: "thao@acme.test", kind: "user" }, { name: null, address: "an.th@acme.test", kind: "recent" }]
      : path.includes("/suggest?q=an.th%40acme.te") ? [{ name: "Tran", address: "tran.th@acme.test", kind: "user" }] : [])) as typeof api.get);
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
  render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><CalendarPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  fireEvent.click(await screen.findByRole("button", { name: new RegExp(en.calendar.newEvent) }));
}

const enter = (box: HTMLElement) => { fireEvent.keyDown(box, { key: "Enter", code: "Enter", keyCode: 13, which: 13 }); fireEvent.keyUp(box, { key: "Enter", code: "Enter", keyCode: 13, which: 13 }); };

it("guests of an event are suggested as in a new mail", async () => {
  await newEvent();
  const box = await screen.findByRole("combobox", { name: en.calendar.fields.guests });
  const guests = () => [...box.closest(".ant-select")!.querySelectorAll(".ant-select-selection-item")].map((x) => x.textContent);
  fireEvent.change(box, { target: { value: "th" } });
  await screen.findByText("Thao Nguyen");
  enter(box);
  await waitFor(() => expect(guests()).toEqual(["thao@acme.test"]));

  // Not offered again; the next one with the mouse.
  fireEvent.change(box, { target: { value: "th" } });
  fireEvent.click(await screen.findByText("an.th@acme.test", { selector: ".ant-select-item-option .bm-strong" }));
  await waitFor(() => expect(guests()).toEqual(["thao@acme.test", "an.th@acme.test"]));

  // A whole address typed is taken as it is, whoever else is suggested for it, and what is left in the field when leaving it too.
  fireEvent.change(box, { target: { value: "an.th@acme.te" } });
  await screen.findByText("Tran");
  enter(box);
  await waitFor(() => expect(guests()[2]).toBe("an.th@acme.te"));
  fireEvent.focus(box);
  fireEvent.change(box, { target: { value: "bo@x.test" } });
  fireEvent.blur(box);
  await waitFor(() => expect(guests()[3]).toBe("bo@x.test"));
}, 60_000);

it("a new event begins with typing its title", async () => {
  // As browsers do, unlike jsdom: what is not drawn cannot get the focus.
  const focus = HTMLElement.prototype.focus;
  vi.spyOn(HTMLElement.prototype, "focus").mockImplementation(function (this: HTMLElement, o?: FocusOptions) { if (!this.closest("[style*='display: none']")) focus.call(this, o); });
  await newEvent();
  const title = await screen.findByLabelText(en.calendar.fields.title);
  await waitFor(() => {
    fireEvent(document.querySelector(".ant-modal")!, new Event("webkitAnimationEnd", { bubbles: true })); // jsdom draws no animation
    expect(document.activeElement).toBe(title);
  });
}, 30_000);
