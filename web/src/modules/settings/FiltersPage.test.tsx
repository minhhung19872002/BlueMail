import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import { FiltersPage } from "./FiltersPage";
import { noActions, rulesApi, type Filter } from "./rulesApi";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

describe("FiltersPage", () => {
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
});
