import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "../../api/client";
import i18n from "../../i18n";
import * as settingsApi from "../settings/settingsApi";
import { CalendarGroups } from "./CalendarGroups";
import "../../testCleanup";

window.matchMedia ??= ((q: string) => ({ matches: false, media: q, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as never;

afterEach(() => vi.restoreAllMocks());

describe("saving a calendar group (BUG-689)", () => {
  it("keeps the dialog and the name when the group was not kept, and says why", async () => {
    vi.spyOn(settingsApi, "useSettings").mockReturnValue({ calendarGroups: [] } as never);
    const save = vi.fn(() => Promise.reject(new ApiError(400, "settings_list_full", "The list is full")));
    vi.spyOn(settingsApi, "useSaveSettings").mockReturnValue(save as never);
    render(<App><CalendarGroups shown={["a"]} available={["a"]} onOpen={() => undefined} /></App>);
    fireEvent.click(screen.getByRole("button", { name: new RegExp(i18n.t("calendar.groups.button")) }));
    fireEvent.click(await screen.findByText(i18n.t("calendar.groups.save")));
    const name = await screen.findByRole("textbox", { name: i18n.t("calendar.groups.name") });
    fireEvent.change(name, { target: { value: "Team" } });
    fireEvent.click(screen.getByRole("button", { name: "OK" }));
    expect(await screen.findByText("The list is full")).toBeTruthy();
    await waitFor(() => expect(save).toHaveBeenCalledTimes(1));
    expect((screen.getByRole("textbox", { name: i18n.t("calendar.groups.name") }) as HTMLInputElement).value).toBe("Team");
  }, 30_000);

  it("says that a group of the same name is replaced (BUG-753)", async () => {
    vi.spyOn(settingsApi, "useSettings").mockReturnValue({ calendarGroups: [{ id: "g", name: "Team", members: ["b"] }] } as never);
    vi.spyOn(settingsApi, "useSaveSettings").mockReturnValue(vi.fn() as never);
    render(<App><CalendarGroups shown={["a"]} available={["a", "b"]} onOpen={() => undefined} /></App>);
    fireEvent.click(screen.getByRole("button", { name: new RegExp(i18n.t("calendar.groups.button")) }));
    fireEvent.click(await screen.findByText(i18n.t("calendar.groups.save")));
    const name = await screen.findByRole("textbox", { name: i18n.t("calendar.groups.name") });
    fireEvent.change(name, { target: { value: "Tea" } });
    expect(screen.queryByText(i18n.t("calendar.groups.replaces"))).toBeNull();
    fireEvent.change(name, { target: { value: "Team " } });
    expect(await screen.findByText(i18n.t("calendar.groups.replaces"))).toBeTruthy();
  }, 30_000);

  it("keeps a group another device added meanwhile", async () => {
    const [here, there] = [{ id: "g", name: "Team", members: ["b"] }, { id: "p", name: "Phone", members: ["b"] }];
    vi.spyOn(settingsApi, "useSettings").mockReturnValue({ calendarGroups: [here] } as never);
    let stored = { calendarGroups: [here, there] };
    vi.spyOn(settingsApi, "useSaveSettings").mockReturnValue((async (p: settingsApi.SettingsPatch) => {
      stored = { ...stored, ...(typeof p === "function" ? p(stored as never) : p) } as typeof stored;
    }) as never);
    render(<App><CalendarGroups shown={["a"]} available={["a", "b"]} onOpen={() => undefined} /></App>);
    fireEvent.click(screen.getByRole("button", { name: new RegExp(i18n.t("calendar.groups.button")) }));
    fireEvent.click(await screen.findByText(i18n.t("calendar.groups.save")));
    fireEvent.change(await screen.findByRole("textbox", { name: i18n.t("calendar.groups.name") }), { target: { value: "Team" } });
    fireEvent.click(screen.getByRole("button", { name: "OK" }));
    await waitFor(() => expect(stored.calendarGroups.map((g) => [g.name, g.members])).toEqual([["Phone", ["b"]], ["Team", ["a"]]]));
  }, 30_000);
});
