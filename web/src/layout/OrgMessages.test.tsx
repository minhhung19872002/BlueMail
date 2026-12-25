import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { OrgMessages, orgMessagesApi, type OrgMessage } from "./OrgMessages";
import "../testCleanup";

const me = { launcherTiles: true };
vi.mock("../session", () => ({ useMe: () => me }));

const msg = (id: string, extra: Partial<OrgMessage> = {}): OrgMessage =>
  ({ id, title: `Title ${id}`, body: `Body ${id}`, buttonText: null, buttonUrl: null, urgent: false, endAt: null, ...extra });

const page = () => render(
  <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><OrgMessages /></QueryClientProvider>);

let report: ReturnType<typeof vi.spyOn>;
beforeEach(() => {
  window.matchMedia ??= (() => ({ matches: false, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {} })) as never;
  report = vi.spyOn(orgMessagesApi, "report").mockImplementation(() => undefined);
});
afterEach(() => {
  vi.restoreAllMocks();
  me.launcherTiles = true;
});

describe("OrgMessages (P-MAIL-25)", () => {
  it("shows a message as text, tells what was done with it, and goes on to the next when closed", async () => {
    vi.spyOn(orgMessagesApi, "list").mockResolvedValue([
      msg("a", { urgent: true, body: "<b>one</b>\ntwo", buttonText: "Read", buttonUrl: "https://hr.example.vn/x" }), msg("b"),
    ]);
    page();
    expect((await screen.findByRole("alert")).textContent).toContain("<b>one</b>\ntwo");
    expect(screen.queryByText("Title b")).toBeNull();
    expect(report.mock.calls).toEqual([["a", "SHOWN"]]);
    const link = screen.getByRole("link", { name: "Read" });
    expect([link.getAttribute("href"), link.getAttribute("target"), link.getAttribute("rel")]).toEqual(["https://hr.example.vn/x", "_blank", "noopener noreferrer"]);
    fireEvent.click(link);
    fireEvent.click(screen.getByRole("button", { name: "common.close" }));
    expect(await screen.findByText("Title b")).toBeTruthy();
    expect(report.mock.calls).toEqual([["a", "SHOWN"], ["a", "CLICKED"], ["a", "DISMISSED"], ["b", "SHOWN"]]);
  }, 30_000);

  it("takes a message away when its time is over", async () => {
    vi.spyOn(orgMessagesApi, "list").mockResolvedValue([msg("a", { endAt: new Date(Date.now() + 400).toISOString() })]);
    page();
    await screen.findByText("Title a");
    await waitFor(() => expect(screen.queryByText("Title a")).toBeNull(), { timeout: 5000 });
  }, 30_000);

  it("counts a message as seen only when the page is on the screen", async () => {
    const visible = vi.spyOn(document, "visibilityState", "get").mockReturnValue("hidden");
    vi.spyOn(orgMessagesApi, "list").mockResolvedValue([msg("a")]);
    page();
    await screen.findByText("Title a");
    expect(report).not.toHaveBeenCalled();
    visible.mockReturnValue("visible");
    act(() => void document.dispatchEvent(new Event("visibilitychange")));
    expect(report.mock.calls).toEqual([["a", "SHOWN"]]);
  }, 30_000);

  it("shows nothing when it cannot be read, and does not ask without BlueAdmin", async () => {
    const list = vi.spyOn(orgMessagesApi, "list").mockRejectedValue(new Error("away"));
    const first = page();
    await waitFor(() => expect(list).toHaveBeenCalled());
    expect(first.container.innerHTML).toBe("");
    me.launcherTiles = false;
    list.mockClear();
    page();
    await new Promise((r) => setTimeout(r, 20));
    expect(list).not.toHaveBeenCalled();
  }, 30_000);
});
