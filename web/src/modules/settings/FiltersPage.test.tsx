import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import en from "../../i18n/locales/en.json";
import { FiltersPage } from "./FiltersPage";
import type { Labels } from "../../api/types";
import { noActions, ownLabels, rulesApi, type Filter } from "./rulesApi";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const page = () => render(<MemoryRouter><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><App><FiltersPage /></App></QueryClientProvider></MemoryRouter>);
const filterOf = (id: string, more: Partial<Filter["actions"]> = {}) => ({ id, criteria: `from:${id}`, actions: { ...noActions, star: true, ...more }, isEnabled: true, sortOrder: 0 }) as Filter;
const okButton = () => document.querySelector<HTMLButtonElement>(".ant-modal-footer .ant-btn-primary")!;
const wait = (ms: number) => new Promise((r) => setTimeout(r, ms));

describe("FiltersPage", () => {
  it("keeps both boxes ticked quickly one after the other (BUG-764)", async () => {
    let stored = { blockedTopLevelDomains: [], blockedEncodings: ["THAI"], theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM", undoSendSeconds: 10 };
    vi.spyOn(api, "get").mockImplementation((async (path: string) => (path.includes("/me/settings") ? stored : [])) as typeof api.get);
    const patch = vi.spyOn(api, "patch").mockImplementation((async (_: string, body: object) => {
      await new Promise((r) => setTimeout(r, 20));
      return (stored = { ...stored, ...body });
    }) as typeof api.patch);
    render(<MemoryRouter><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><App><FiltersPage /></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(await screen.findByRole("tab", { name: /blocked/i }));
    for (const name of [/greek/i, /thai/i, /korean/i]) fireEvent.click(await screen.findByRole("checkbox", { name }));
    await waitFor(() => expect(patch).toHaveBeenCalledTimes(3));
    await waitFor(() => expect([...stored.blockedEncodings].sort()).toEqual(["GREEK", "KOREAN"]));
  }, 30_000);

  it("does not save while the mail a filter is to be applied to is being counted (BUG-763)", async () => {
    const filter = { id: "f1", criteria: "from:an", actions: { ...noActions, star: true }, isEnabled: true } as Filter;
    vi.spyOn(api, "get").mockResolvedValue([]);
    vi.spyOn(rulesApi, "filters").mockResolvedValue([filter]);
    vi.spyOn(rulesApi, "forwarding").mockResolvedValue({ externalAllowed: true, addresses: [] });
    let count: (n: number) => void = () => undefined;
    vi.spyOn(rulesApi, "matches").mockImplementation(() => new Promise((r) => { count = r; }));
    const save = vi.spyOn(rulesApi, "saveFilter").mockResolvedValue("f1");
    const apply = vi.spyOn(rulesApi, "apply").mockResolvedValue({ id: "j", status: "DONE", total: 7, done: 7 } as Awaited<ReturnType<typeof rulesApi.apply>>);
    render(<MemoryRouter><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><App><FiltersPage /></App></QueryClientProvider></MemoryRouter>);
    fireEvent.click(await screen.findByLabelText("Edit filter"));
    const matches = vi.mocked(rulesApi.matches);
    await waitFor(() => expect(matches).toHaveBeenCalledTimes(1), { timeout: 3000 });
    act(() => count(5));
    fireEvent.click(await screen.findByText(/existing|matching/i, { selector: ".ant-checkbox-label, .ant-checkbox-label *" }));

    fireEvent.change(document.querySelector("#filter-criteria")!, { target: { value: "from:anna" } });
    const ok = () => document.querySelector<HTMLButtonElement>(".ant-modal-footer .ant-btn-primary")!;
    fireEvent.click(ok());
    expect(save).not.toHaveBeenCalled();

    await waitFor(() => expect(matches).toHaveBeenCalledTimes(2), { timeout: 3000 });
    act(() => count(7));
    await waitFor(() => expect(ok().disabled).toBe(false));
    fireEvent.click(ok());
    await waitFor(() => expect(apply).toHaveBeenCalledWith("f1"));
  }, 30_000);

  it("lets a forward be taken off when its address is no longer verified", async () => {
    vi.spyOn(api, "get").mockResolvedValue([]);
    vi.spyOn(rulesApi, "filters").mockResolvedValue([filterOf("an", { forwardTo: "old@x.test" })]);
    vi.spyOn(rulesApi, "forwarding").mockResolvedValue({ externalAllowed: true, addresses: [] });
    const save = vi.spyOn(rulesApi, "saveFilter").mockResolvedValue("an");
    page();
    fireEvent.click(await screen.findByLabelText("Edit filter"));
    fireEvent.mouseDown(await waitFor(() => document.querySelector(".ant-modal .ant-select-clear")!));
    fireEvent.click(okButton());
    await waitFor(() => expect(save).toHaveBeenCalled());
    expect(save.mock.calls[0]![0].actions).toMatchObject({ star: true, forwardTo: null });
  }, 30_000);

  it("says which filter is skipped because its condition cannot be read", async () => {
    vi.spyOn(api, "get").mockResolvedValue([]);
    vi.spyOn(rulesApi, "filters").mockResolvedValue([filterOf("an"), { ...filterOf("broken"), problem: "dangling_or" }]);
    page();
    const said = await screen.findAllByText(/filter is skipped/i);
    expect(said).toHaveLength(1);
    expect(said[0]!.closest(".ant-list-item")!.textContent).toContain("from:broken");
  }, 30_000);

  it("names a label that is hidden in the folder list", async () => {
    const label = { id: "11111111-2222-3333-4444-555555555555", name: "Receipts", systemKey: null, showInList: "HIDE" };
    vi.spyOn(ownLabels, "queryFn").mockResolvedValue({ labels: [label] } as unknown as Labels);
    vi.spyOn(api, "get").mockResolvedValue([]);
    vi.spyOn(rulesApi, "filters").mockResolvedValue([filterOf("an", { labelIds: [label.id] })]);
    page();
    fireEvent.click(await screen.findByLabelText("Edit filter"));
    await waitFor(() => expect(document.querySelector(".ant-modal .ant-select-selection-item")?.textContent).toBe("Receipts"));
  }, 30_000);

  it("reads an import once: the file is not sent to the address of the page as well", async () => {
    vi.spyOn(api, "get").mockResolvedValue([]);
    const open = vi.spyOn(XMLHttpRequest.prototype, "open").mockImplementation(() => undefined);
    vi.spyOn(XMLHttpRequest.prototype, "send").mockImplementation(() => undefined);
    vi.spyOn(XMLHttpRequest.prototype, "setRequestHeader").mockImplementation(() => undefined);
    const read = vi.spyOn(rulesApi, "importXml").mockResolvedValue({ imported: 1, problems: [] });
    page();
    await screen.findByText("Filters", { selector: ".ant-tabs-tab-btn" });
    fireEvent.change(document.querySelector("input[type=file]")!, { target: { files: [new File(["<feed/>"], "mailFilters.xml", { type: "text/xml" })] } });
    await waitFor(() => expect(read).toHaveBeenCalledTimes(1));
    await act(() => wait(100));
    expect(open).not.toHaveBeenCalled();
  }, 30_000);

  it("keeps both of two moves made quickly one after the other", async () => {
    let order = ["a", "b", "c", "d"];
    let saved = () => undefined as void;
    const first = new Promise<void>((r) => { saved = r; });
    const shown = () => [...document.querySelectorAll("code.bm-query")].map((x) => x.textContent);
    vi.spyOn(api, "get").mockResolvedValue([]);
    vi.spyOn(rulesApi, "filters").mockImplementation(async () => order.map((id) => filterOf(id)));
    vi.spyOn(rulesApi, "reorder").mockImplementation(async (ids) => { await first; order = ids; return true; });
    page();
    await screen.findByText("from:a");
    fireEvent.click(screen.getAllByLabelText("Move down")[0]!); // b a c d
    await waitFor(() => expect(shown()[0]).toBe("from:b")); // not saved yet
    fireEvent.click(screen.getAllByLabelText("Move down")[2]!); // b a d c
    saved();
    await waitFor(() => expect(order).toEqual(["b", "a", "d", "c"]));
    await act(() => wait(50));
    expect(shown()).toEqual(["from:b", "from:a", "from:d", "from:c"]);
  }, 30_000);

  it("opens a filter again as it was just saved", async () => {
    let stored = filterOf("an");
    let reads = 0;
    vi.spyOn(api, "get").mockResolvedValue([]);
    vi.spyOn(rulesApi, "filters").mockImplementation(async () => { if (reads++ > 0) await wait(300); return [stored]; });
    vi.spyOn(rulesApi, "saveFilter").mockImplementation(async (f) => { stored = { ...stored, ...f, id: "an" }; return "an"; });
    page();
    const box = () => document.querySelector<HTMLTextAreaElement>("#filter-criteria");
    fireEvent.click(await screen.findByLabelText("Edit filter"));
    fireEvent.change(await waitFor(() => box()!), { target: { value: "from:anna" } });
    fireEvent.click(okButton());
    await waitFor(() => expect(box()).toBeNull(), { timeout: 5000 });
    fireEvent.click(screen.getByLabelText("Edit filter"));
    expect(box()!.value).toBe("from:anna");
  }, 30_000);
});

it("says that a filter was not saved beside the button, without blaming the search text when the server is away", async () => {
  vi.spyOn(api, "get").mockResolvedValue([]);
  vi.spyOn(rulesApi, "filters").mockResolvedValue([filterOf("an")]);
  vi.spyOn(rulesApi, "forwarding").mockResolvedValue({ externalAllowed: true, addresses: [] });
  vi.spyOn(rulesApi, "matches").mockResolvedValue(5);
  vi.spyOn(rulesApi, "saveFilter").mockRejectedValue(new TypeError("Failed to fetch"));
  page();
  fireEvent.click(await screen.findByLabelText("Edit filter"));
  await waitFor(() => expect(okButton().disabled).toBe(false));
  fireEvent.click(okButton());
  await waitFor(() => expect(document.querySelector(".ant-message-notice")?.textContent).toBe(en.errors.generic));
  expect(document.querySelector(".ant-modal .ant-input-status-error")).toBeNull();
  await waitFor(() => expect(okButton().classList.contains("ant-btn-loading")).toBe(false));
  expect(document.querySelector<HTMLTextAreaElement>("#filter-criteria")!.value).toBe("from:an");
}, 30_000);
