import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { composeApi, emptyDraft } from "./composeApi";
import { useCompose } from "./composeStore";
import { ComposeWindow } from "./ComposeWindow";
import "../../i18n";
import "../../testCleanup";

vi.mock("./LazyMailEditor", () => ({ MailEditor: () => null }));
window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => {
  vi.restoreAllMocks();
  useCompose.setState({ windows: [] });
});

describe("ComposeWindow", () => {
  it("sends to an address that is typed but not yet a chip, and not without one that is no address (BUG-652)", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("settings")
      ? { theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 10, composeFormat: "HTML" } : path.includes("labels") ? { labels: [] } : [])) as typeof api.get);
    const saved: string[][] = [];
    const send = vi.fn(() => new Promise<never>(() => undefined));
    vi.spyOn(composeApi, "suggest").mockResolvedValue([]);
    vi.spyOn(composeApi, "in").mockReturnValue({ fromOptions: async () => [], save: async (...a: unknown[]) => {
      saved.push((a.find((x) => typeof x === "object" && x !== null && "to" in x) as { to: { address: string }[] }).to.map((r) => r.address));
      return { id: "d1", version: 1 };
    }, send } as unknown as ReturnType<typeof composeApi.in>);
    useCompose.getState().open({ initial: { ...emptyDraft(), to: [{ name: null, address: "an@x.test" }], subject: "Hello", html: "<p>Hi</p>" }, mailboxId: null });
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: ["x.test"] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><ComposeWindow w={useCompose.getState().windows[0]!} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    const to = (await screen.findAllByLabelText(en.compose.to)).find((x) => x.tagName === "INPUT")!;
    const subject = screen.getByLabelText(en.compose.subject);

    fireEvent.change(to, { target: { value: "binh" } });
    fireEvent.keyDown(subject, { key: "Enter", ctrlKey: true });
    await screen.findByText(en.compose.invalidAddress.replace("{text}", "binh"));
    expect(send).not.toHaveBeenCalled();

    fireEvent.change(to, { target: { value: "binh@x.test" } });
    fireEvent.keyDown(subject, { key: "Enter", ctrlKey: true });
    await waitFor(() => expect(send).toHaveBeenCalled());
    expect(saved.at(-1)).toEqual(["an@x.test", "binh@x.test"]);
  }, 30_000);

  it("sends once when Ctrl+Enter is held or pressed twice (BUG-649)", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("settings")
      ? { theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 10, composeFormat: "HTML" } : path.includes("labels") ? { labels: [] } : [])) as typeof api.get);
    let refuse: (e: Error) => void = () => undefined;
    const send = vi.fn(() => new Promise<never>((_, no) => { refuse = no; }));
    vi.spyOn(composeApi, "in").mockReturnValue({ fromOptions: async () => [], save: async () => ({ id: "d1", version: 1 }), send } as unknown as ReturnType<typeof composeApi.in>);
    useCompose.getState().open({ initial: { ...emptyDraft(), to: [{ name: null, address: "an@x.test" }], subject: "Hello", html: "<p>Hi</p>" }, mailboxId: null });
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: ["x.test"] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><ComposeWindow w={useCompose.getState().windows[0]!} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    const subject = await screen.findByLabelText(en.compose.subject);
    const press = () => fireEvent.keyDown(subject, { key: "Enter", ctrlKey: true });
    press();
    press();
    await waitFor(() => expect(send).toHaveBeenCalled());
    await new Promise((r) => setTimeout(r, 200));
    expect(send).toHaveBeenCalledTimes(1);

    // Refused: the window is still there and can send again.
    refuse(new Error("no connection"));
    await screen.findByText(en.errors.actionFailed);
    press();
    await waitFor(() => expect(send).toHaveBeenCalledTimes(2));
  }, 30_000);

  it("schedules for later today by the person's clock, and never for a time that is past", async () => {
    vi.useFakeTimers({ toFake: ["Date"], now: new Date("2026-12-24T05:00:00Z") }); // 18:00 on the 23rd in Pago Pago
    try {
      vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("settings")
        ? { theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 10, composeFormat: "HTML" } : path.includes("labels") ? { labels: [] } : [])) as typeof api.get);
      const send = vi.fn(() => new Promise<never>(() => undefined));
      vi.spyOn(composeApi, "in").mockReturnValue({ fromOptions: async () => [], save: async () => ({ id: "d1", version: 1 }), send } as unknown as ReturnType<typeof composeApi.in>);
      useCompose.getState().open({ initial: { ...emptyDraft(), to: [{ name: null, address: "an@x.test" }], subject: "Hello", html: "<p>Hi</p>" }, mailboxId: null });
      const me = { email: "me@x.test", locale: "en", timeZone: "Pacific/Pago_Pago", hourCycle: null, weekStart: 1, permissions: [], domains: ["x.test"] } as unknown as Me;
      render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><ComposeWindow w={useCompose.getState().windows[0]!} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
      await screen.findByLabelText(en.compose.subject);
      fireEvent.click(document.querySelector(".ant-dropdown-trigger.ant-btn-primary, .ant-dropdown-button .ant-dropdown-trigger, .ant-space-compact .ant-dropdown-trigger")!);
      fireEvent.click(await screen.findByText(en.compose.schedule.custom));
      const input = (await waitFor(() => { const x = document.querySelector<HTMLInputElement>(".ant-modal .ant-picker input"); if (!x) throw new Error("no picker"); return x; }));
      const pick = (value: string) => {
        fireEvent.mouseDown(input);
        fireEvent.focus(input);
        fireEvent.change(input, { target: { value } });
        fireEvent.click(document.querySelector(".ant-picker-ok button")!);
      };
      const ok = () => document.querySelector<HTMLButtonElement>(".ant-modal-footer .ant-btn-primary")!;
      pick("2026-12-23 10:00:00");
      expect(ok().disabled, "past").toBe(true);
      pick("2026-12-23 20:00:00");
      expect(ok().disabled, "later today").toBe(false);
      fireEvent.click(ok());
      await waitFor(() => expect(send).toHaveBeenCalledWith("d1", expect.objectContaining({ scheduleAt: "2026-12-24T07:00:00.000Z" })));
    } finally {
      vi.useRealTimers();
    }
  }, 30_000);

  it("keeps a half-typed name when the window is minimised", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("settings")
      ? { theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 10, composeFormat: "HTML" } : path.includes("labels") ? { labels: [] } : [])) as typeof api.get);
    vi.spyOn(composeApi, "suggest").mockResolvedValue([]);
    vi.spyOn(composeApi, "in").mockReturnValue({ fromOptions: async () => [], save: async () => ({ id: "d1", version: 1 }) } as unknown as ReturnType<typeof composeApi.in>);
    useCompose.getState().open({ initial: { ...emptyDraft(), subject: "Hello", html: "<p>Hi</p>" }, mailboxId: null });
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: ["x.test"] } as unknown as Me;
    const Window = () => { const w = useCompose((s) => s.windows)[0]; return w ? <ComposeWindow w={w} /> : null; };
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><Window /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    const to = async () => (await screen.findAllByLabelText(en.compose.to)).find((x): x is HTMLInputElement => x.tagName === "INPUT")!;
    fireEvent.change(await to(), { target: { value: "binh" } });
    fireEvent.click(screen.getByLabelText(en.compose.minimize));
    fireEvent.click(await screen.findByText("Hello"));
    expect((await to()).value).toBe("binh");
    // Made a chip or taken away: it does not come back.
    fireEvent.change(await to(), { target: { value: "" } });
    fireEvent.click(screen.getByLabelText(en.compose.minimize));
    fireEvent.click(await screen.findByText("Hello"));
    expect((await to()).value).toBe("");
  }, 30_000);
});
