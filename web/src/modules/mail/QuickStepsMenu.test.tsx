import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { mailKeys } from "./mailApi";
import { QuickStepsMenu } from "./QuickSteps";
import "../../i18n";
import "../../testCleanup";

afterEach(() => vi.restoreAllMocks());

describe("QuickStepsMenu", () => {
  it("draws the lists again when a later action fails: the first ones were done (BUG-657)", async () => {
    vi.spyOn(api, "get").mockResolvedValue({ quickSteps: [{ id: "s1", name: "Done", actions: [{ action: "markRead", labelId: null }, { action: "archive", labelId: null }] }],
      theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM" });
    const post = vi.spyOn(api, "post").mockResolvedValueOnce({}).mockRejectedValueOnce(new Error("no connection"));
    const client = new QueryClient();
    const again = vi.spyOn(client, "invalidateQueries");
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={client}><App><MeContext.Provider value={me}>
      <QuickStepsMenu rows={{ threadIds: ["t1"] } as never} labels={[]} onLeft={() => undefined} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    await waitFor(() => expect(api.get).toHaveBeenCalled());
    fireEvent.click(screen.getByLabelText(en.quickSteps.title));
    fireEvent.click(await screen.findByText("Done"));
    await screen.findByText(en.errors.actionFailed);
    expect(post).toHaveBeenCalledTimes(2);
    await waitFor(() => expect(again).toHaveBeenCalledWith({ queryKey: mailKeys.lists }));
  }, 30_000);

  it("does not start a step whose label is gone or of another mailbox (BUG-684)", async () => {
    vi.spyOn(api, "get").mockResolvedValue({ quickSteps: [
      { id: "s1", name: "Filed", actions: [{ action: "archive", labelId: null }, { action: "addLabel", labelId: "gone" }] },
      { id: "s2", name: "Kept", actions: [{ action: "addLabel", labelId: "l1" }] }], theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM" });
    const post = vi.spyOn(api, "post").mockResolvedValue({});
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}>
      <QuickStepsMenu rows={{ threadIds: ["t1"] } as never} labels={[{ id: "l1", systemKey: null, name: "L1" }] as never} onLeft={() => undefined} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    await waitFor(() => expect(api.get).toHaveBeenCalled());
    fireEvent.click(screen.getByLabelText(en.quickSteps.title));
    fireEvent.click(await screen.findByText("Filed"));
    fireEvent.click(screen.getByText("Kept"));
    await screen.findByText(en.quickSteps.done.replace("{name}", "Kept"));
    expect(post.mock.calls.map(([, b]) => (b as { action: string }).action)).toEqual(["addLabel"]);
  }, 30_000);

  it("keeps a step another device added while the dialog was open", async () => {
    const step = (id: string) => ({ id, name: id, actions: [{ action: "archive", labelId: null }] });
    let stored = { quickSteps: [step("Here")], theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM" };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => path.includes("settings") ? stored : { labels: [] }) as typeof api.get);
    vi.spyOn(api, "patch").mockImplementation((async (_: string, b: object) => { stored = { ...stored, ...b }; return stored; }) as typeof api.patch);
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}>
      <QuickStepsMenu rows={{ threadIds: ["t1"] } as never} labels={[]} onLeft={() => undefined} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    await waitFor(() => expect(api.get).toHaveBeenCalled());
    fireEvent.click(screen.getByLabelText(en.quickSteps.title));
    await screen.findByText("Here");
    fireEvent.click(screen.getByText(en.quickSteps.manage));
    fireEvent.change(await screen.findByDisplayValue("Here"), { target: { value: "Changed" } });
    stored = { ...stored, quickSteps: [step("Here"), step("Phone")] };
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-footer .ant-btn-primary")!);
    await waitFor(() => expect(stored.quickSteps.map((s) => s.name)).toEqual(["Changed", "Phone"]));
  }, 30_000);
});
