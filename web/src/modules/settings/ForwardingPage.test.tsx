import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import "../../i18n";
import "../../testCleanup";
import { ForwardingPage } from "./ForwardingPage";
import { rulesApi } from "./rulesApi";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const wait = (ms: number) => new Promise((r) => setTimeout(r, ms));

describe("ForwardingPage", () => {
  it("a change made while the one before it is being saved builds on that one", async () => {
    let active = { id: "a" as string | null, keepCopy: true };
    vi.spyOn(rulesApi, "forwarding").mockImplementation(async () => ({ externalAllowed: true,
      addresses: ["a", "b"].map((id) => ({ id, targetEmail: `${id}@x.test`, verified: true, isActive: active.id === id, keepCopy: active.keepCopy })) }));
    let saved = () => undefined as void;
    const first = new Promise<void>((r) => { saved = r; });
    vi.spyOn(rulesApi, "setActive").mockImplementation(async (id, keepCopy) => { await first; active = { id, keepCopy }; return true; });
    render(<QueryClientProvider client={new QueryClient()}><App><ForwardingPage /></App></QueryClientProvider>);
    fireEvent.click(await screen.findByRole("radio", { name: /b@x\.test/ }));
    await waitFor(() => expect(screen.getByRole<HTMLInputElement>("radio", { name: /b@x\.test/ }).checked).toBe(true)); // not saved yet
    fireEvent.click(screen.getByRole("checkbox"));
    saved();
    await waitFor(() => expect(active).toEqual({ id: "b", keepCopy: false }));
    await act(() => wait(50));
    expect(screen.getByRole<HTMLInputElement>("radio", { name: /b@x\.test/ }).checked).toBe(true);
    expect(screen.getByRole<HTMLInputElement>("checkbox").checked).toBe(false);
  }, 30_000);

  it("shows what the server has when a change was refused", async () => {
    vi.spyOn(rulesApi, "forwarding").mockResolvedValue({ externalAllowed: true, addresses: [
      { id: "a", targetEmail: "a@x.test", verified: true, isActive: false, keepCopy: true }] });
    vi.spyOn(rulesApi, "setActive").mockRejectedValue(new Error("no"));
    render(<QueryClientProvider client={new QueryClient()}><App><ForwardingPage /></App></QueryClientProvider>);
    fireEvent.click(await screen.findByRole("radio", { name: /a@x\.test/ }));
    await act(() => wait(50));
    await waitFor(() => expect(screen.getByRole<HTMLInputElement>("radio", { name: /a@x\.test/ }).checked).toBe(false));
  }, 30_000);
});
