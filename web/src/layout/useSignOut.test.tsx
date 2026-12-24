import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../api/client";
import type { Me } from "../api/types";
import * as auth from "../auth/auth";
import en from "../i18n/locales/en.json";
import { forgetUnsaved, watchUnsaved } from "../modules/compose/unsaved";
import * as mailApi from "../modules/mail/mailApi";
import { MeContext } from "../session";
import { useSignOut } from "./useSignOut";
import "../i18n";
import "../testCleanup";

afterEach(() => { vi.restoreAllMocks(); forgetUnsaved(); });

function Out() {
  const leave = useSignOut();
  return <button type="button" onClick={() => void leave()}>out</button>;
}

function show(emptyTrashOnSignOut: boolean) {
  vi.spyOn(api, "get").mockResolvedValue({ emptyTrashOnSignOut, theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM" });
  const out = vi.spyOn(auth, "signOut").mockResolvedValue();
  const empty = vi.spyOn(mailApi, "emptyOwnTrash").mockResolvedValue();
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
  const client = new QueryClient();
  render(<MemoryRouter><QueryClientProvider client={client}><App><MeContext.Provider value={me}><Out /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  return { out, empty, ready: () => waitFor(() => expect(client.isFetching()).toBe(0)) };
}

describe("useSignOut", () => {
  it("asks when a message being written could not be saved (BUG-658)", async () => {
    const { out } = show(false);
    const save = vi.fn(async () => false);
    watchUnsaved("w1", { any: () => true, save });
    fireEvent.click(screen.getByText("out"));
    await screen.findAllByText(en.auth.unsavedTitle);
    expect(save).toHaveBeenCalled();
    expect(out).not.toHaveBeenCalled();
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-confirm-btns .ant-btn-dangerous")!);
    await waitFor(() => expect(out).toHaveBeenCalledTimes(1));
  }, 30_000);

  it("empties Trash first when the person chose so (BUG-659)", async () => {
    const { out, empty, ready } = show(true);
    await ready();
    fireEvent.click(screen.getByText("out"));
    await waitFor(() => expect(out).toHaveBeenCalledTimes(1));
    expect(empty).toHaveBeenCalledTimes(1);
  }, 30_000);
});
