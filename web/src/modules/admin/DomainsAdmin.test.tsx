import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { AdminPermission } from "./adminApi";
import { DomainsAdmin } from "./DomainsAdmin";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: Object.values(AdminPermission), domains: [] } as unknown as Me;
const page = () => render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><DomainsAdmin /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);

const domain = { id: "d1", domain: "x.test", isPrimary: true, verified: true, aliasOf: null, mxOk: true, spfOk: true, dkimOk: true, dmarcOk: true, mtaStsOk: true,
  lastCheckedAt: null, dkimKeys: [], mailRouting: "AUTHORITATIVE", catchAllTarget: "all@x.test" };

describe("catch-all address", () => {
  it("saving without a change keeps it, clearing the box removes it (BUG-641)", async () => {
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("/domains/") ? { domain, records: [] } : [domain])) as typeof api.get);
    const sent: unknown[] = [];
    for (const m of ["put", "post", "patch"] as const) vi.spyOn(api, m).mockImplementation((async (_: string, body: unknown) => { sent.push(body); return true; }) as never);
    page();
    fireEvent.click(await screen.findByText("x.test"));
    const box = await screen.findByLabelText(en.admin.domains.catchAll);
    fireEvent.click(box.parentElement!.querySelector("button")!);
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(Object.values(sent[0] as object)).toEqual(["all@x.test"]);
    fireEvent.change(box, { target: { value: "" } });
    fireEvent.click(box.parentElement!.querySelector("button")!);
    await waitFor(() => expect(sent).toHaveLength(2));
    expect(Object.values(sent[1] as object)).toEqual([null]);
  }, 30_000);
});

describe("mail of the domain goes elsewhere", () => {
  const open = async (mailRouting: string, state: string) => {
    const records = [{ kind: "MX", type: "MX", name: "x.test", expected: "10 mx.ours.test", required: true, state, found: ["mx.other.test"] }];
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("/domains/") ? { domain: { ...domain, mailRouting }, records } : [domain])) as typeof api.get);
    page();
    fireEvent.click(await screen.findByText("x.test"));
    await screen.findByText(en.admin.domains.routing.title);
  };
  const warning = en.admin.domains.mxElsewhere.replace("{servers}", "mx.other.test");

  it("says that BlueMail refuses mail to people of the other system (BUG-739)", async () => {
    await open("AUTHORITATIVE", "WRONG");
    screen.getByText(warning);
  }, 30_000);

  it.each([["INTERNAL_RELAY", "WRONG"], ["AUTHORITATIVE", "OK"]])("says nothing for %s with the MX %s", async (routing, state) => {
    await open(routing, state);
    expect(screen.queryByText(warning)).toBeNull();
  }, 30_000);
});

describe("the MX of a domain shared with another mail system", () => {
  it.each([["INTERNAL_RELAY", 0], ["AUTHORITATIVE", 1]])("%s: called wrong %i times (BUG-1029)", async (mailRouting, wrong) => {
    const records = [{ kind: "MX", type: "MX", name: "x.test", expected: "10 mx.ours.test", required: true, state: "WRONG", found: ["mx.other.test"] }];
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("/domains/") ? { domain: { ...domain, mailRouting }, records } : [domain])) as typeof api.get);
    page();
    fireEvent.click(await screen.findByText("x.test"));
    await screen.findByText(en.admin.domains.found.replace("{value}", "mx.other.test"));
    expect(screen.queryAllByText(en.admin.domains.st.WRONG)).toHaveLength(wrong);
    expect(screen.queryAllByText(en.admin.domains.mxShared)).toHaveLength(1 - wrong);
  }, 30_000);
});

describe("catch-all address after saving", () => {
  it("is shown when the domain is opened again", async () => {
    let stored: string | null = null;
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("/domains/") ? { domain: { ...domain, catchAllTarget: stored }, records: [] } : [domain])) as typeof api.get);
    const put = vi.spyOn(api, "put").mockImplementation((async (_: string, body: { target: string | null }) => { stored = body.target; return true; }) as never);
    page();
    fireEvent.click(await screen.findByText("x.test"));
    const box = await screen.findByLabelText(en.admin.domains.catchAll);
    fireEvent.change(box, { target: { value: "all@x.test" } });
    fireEvent.click(box.parentElement!.querySelector("button")!);
    await waitFor(() => expect(put).toHaveBeenCalledTimes(1));
    fireEvent.click(document.querySelector<HTMLElement>(".ant-drawer-close")!);
    await waitFor(() => expect(screen.queryByLabelText(en.admin.domains.catchAll)).toBeNull());
    fireEvent.click(screen.getByText("x.test"));
    await waitFor(() => expect(screen.getByLabelText<HTMLInputElement>(en.admin.domains.catchAll).value).toBe("all@x.test"));
  }, 30_000);
});

it("a domain added after an alias is not made an alias of the same one", async () => {
  vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("/domains/") ? { domain, records: [] } : [domain])) as typeof api.get);
  const post = vi.spyOn(api, "post").mockResolvedValue("d2");
  page();
  await screen.findByText("x.test");
  const add = async (name: string) => {
    fireEvent.change(screen.getByLabelText(en.admin.domains.add), { target: { value: name } });
    fireEvent.click(screen.getAllByText(en.admin.add)[0]!);
    await waitFor(() => expect((screen.getByLabelText(en.admin.domains.add) as HTMLInputElement).value).toBe(""));
  };
  fireEvent.mouseDown(screen.getByRole("combobox", { name: en.admin.domains.aliasOf }));
  fireEvent.click(document.querySelector(".ant-select-item-option")!);
  await add("y.test");
  await add("z.test");
  expect(post.mock.calls.map(([, b]) => (b as { aliasOfDomainId: string | null }).aliasOfDomainId)).toEqual(["d1", null]);
}, 30_000);

describe("copying a DNS value", () => {
  it.each([["refuses", { writeText: () => Promise.reject(new Error("denied")) }], ["is missing (no https)", undefined]])("is not passed over in silence when the clipboard %s (BUG-862)", async (_, clipboard) => {
    Object.defineProperty(navigator, "clipboard", { value: clipboard, configurable: true });
    try {
      const records = [{ kind: "MX", type: "MX", name: "x.test", expected: "10 mx.ours.test", required: true, state: "OK", found: [] }];
      vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("/domains/") ? { domain, records } : [domain])) as typeof api.get);
      page();
      fireEvent.click(await screen.findByText("x.test"));
      fireEvent.click((await screen.findAllByLabelText(en.admin.copy))[1]!);
      await screen.findByText(en.admin.copyFailed);
    } finally {
      Reflect.deleteProperty(navigator, "clipboard");
    }
  }, 30_000);
});
