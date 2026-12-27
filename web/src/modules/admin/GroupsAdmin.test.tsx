import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api, ApiError } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { AdminPermission } from "./adminApi";
import { GroupsAdmin } from "./GroupsAdmin";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

vi.mock("../../config", () => ({ config: () => ({ blueIdPortal: "https://id.test" }) }));

afterEach(() => vi.restoreAllMocks());

const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
const page = () => render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><GroupsAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);

const an = { userId: "u1", email: "an@x.test", canRead: true, canSendAs: false, canSendOnBehalf: false };
const box = { id: "s1", email: "sales@x.test", name: "Sales", members: [an] };

describe("shared mailbox members", () => {
  it("two rights ticked quickly are both kept (BUG-643)", async () => {
    let stored = { ...an };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("shared") ? [{ ...box, members: [stored] }] : [])) as typeof api.get);
    let answer: () => void = () => undefined;
    const put = vi.spyOn(api, "put").mockImplementation(((_: string, body: typeof an) => new Promise((ok) => { answer = () => { stored = { ...stored, ...body }; ok(true); }; })) as never);
    page();
    fireEvent.click(await screen.findByText("sales@x.test"));
    const tick = (right: string) => fireEvent.click(screen.getByLabelText(`${right} an@x.test`));
    await screen.findByLabelText(`${en.admin.shared.canSendAs} an@x.test`);
    tick(en.admin.shared.canSendAs);
    tick(en.admin.shared.canSendOnBehalf); // before the first is saved: waits, instead of taking it back
    await waitFor(() => expect(put).toHaveBeenCalledTimes(1));
    answer();
    const as = () => screen.getByLabelText<HTMLInputElement>(`${en.admin.shared.canSendAs} an@x.test`);
    await waitFor(() => { expect(as().checked).toBe(true); expect(as().disabled).toBe(false); });
    tick(en.admin.shared.canSendOnBehalf);
    await waitFor(() => expect(put).toHaveBeenCalledTimes(2));
    expect(put.mock.calls[1]![1]).toMatchObject({ canRead: true, canSendAs: true, canSendOnBehalf: true });
  }, 30_000);
});

describe("group members", () => {
  it("only a collaboration group offers copies to its members, and saves the choice (P-MAIL-27)", async () => {
    const group = { id: "g1", email: "all@x.test", name: "All", description: null, whoCanPost: "DOMAIN", allowExternal: false, moderated: false, members: [], fromBlueId: true };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/groups")
      ? [group, { ...group, id: "g2", email: "team@x.test", name: "Team", collaboration: true, copyToMembers: false }] : [])) as typeof api.get);
    const put = vi.spyOn(api, "put").mockResolvedValue("g2" as never);
    page();
    fireEvent.click(await screen.findByText("all@x.test"));
    await screen.findByLabelText(en.admin.groups.memberEmail);
    expect(screen.queryByText(en.admin.groups.copyToMembers)).toBeNull();
    fireEvent.click(document.querySelector(".ant-drawer-close")!);
    await waitFor(() => expect(screen.queryByLabelText(en.admin.groups.memberEmail)).toBeNull());
    fireEvent.click(screen.getByText("team@x.test"));
    fireEvent.click(await screen.findByText(en.admin.groups.copyToMembers));
    fireEvent.click(screen.getByText(en.admin.save));
    await waitFor(() => expect(put).toHaveBeenCalledTimes(1));
    expect(put.mock.calls[0]![1]).toMatchObject({ copyToMembers: true, name: "Team" });
  }, 30_000);

  it("a refused member address is not reported as a wrong address of the group", async () => {
    const group = { id: "g1", email: "all@x.test", name: "All", description: null, whoCanPost: "DOMAIN", allowExternal: false, moderated: false, members: [] };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.endsWith("/groups") ? [group] : [])) as typeof api.get);
    vi.spyOn(api, "post").mockRejectedValue(new ApiError(400, "validation_failed", "Not valid", [{ field: "email", code: "invalid_email", message: "Enter a valid address" }]));
    page();
    fireEvent.click(await screen.findByText("all@x.test"));
    const box = await screen.findByLabelText(en.admin.groups.memberEmail);
    fireEvent.change(box, { target: { value: "abc" } });
    fireEvent.click(box.parentElement!.querySelector("button")!);
    await waitFor(() => expect(document.querySelector(".ant-message-error")?.textContent).toBe("Enter a valid address"));
    expect(document.querySelector(".ant-form-item-explain-error")).toBeNull();
  }, 30_000);
});
