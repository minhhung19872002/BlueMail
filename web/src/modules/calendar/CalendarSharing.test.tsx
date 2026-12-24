import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import en from "../../i18n/locales/en.json";
import { CalendarSharing } from "./CalendarSharing";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

function open(active: boolean) {
  vi.spyOn(api, "get").mockImplementation((async (path: string) => path.includes("/feed")
    ? { active, detail: active ? "FULL" : null, url: null, allowed: ["BUSY", "FULL"] } : { mine: [], withMe: [] }) as typeof api.get);
  const put = vi.spyOn(api, "put").mockImplementation((() => new Promise(() => undefined)) as typeof api.put);
  render(<QueryClientProvider client={new QueryClient()}><App><CalendarSharing /></App></QueryClientProvider>);
  fireEvent.click(screen.getByText(en.calendar.share.button));
  return put;
}

describe("the public link of a calendar (BUG-672)", () => {
  it("is made once by a double click: the second link stopped the first, which could be the one shown", async () => {
    const put = open(false);
    const make = await screen.findByText(en.calendar.publish.make);
    fireEvent.click(make);
    fireEvent.click(make);
    await waitFor(() => expect(put).toHaveBeenCalled());
    expect(put).toHaveBeenCalledTimes(1);
  }, 30_000);

  it("asks before the link in use stops, and keeps what it shows", async () => {
    const put = open(true);
    fireEvent.click(await screen.findByText(en.calendar.publish.renew));
    await new Promise((r) => setTimeout(r, 50));
    expect(put).not.toHaveBeenCalled();
    await waitFor(() => expect(document.querySelector(".ant-modal-confirm-btns .ant-btn-dangerous")).toBeTruthy(), { timeout: 10_000 });
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-confirm-btns .ant-btn-dangerous")!);
    await waitFor(() => expect(put).toHaveBeenCalledTimes(1));
    expect(put.mock.calls[0]![1]).toEqual({ detail: "FULL" });
  }, 30_000);
});
