import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { ContactsPage, withYear } from "./ContactsPage";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

function open(timeZone: string, people: number, more: { groups?: () => object[]; hasPhoto?: boolean } = {}) {
  const contact = { id: "c1", displayName: "An", emails: [], phones: [], org: null, title: null, notes: null, groupIds: [], isFavorite: false, hasPhoto: more.hasPhoto ?? false };
  vi.spyOn(api, "get").mockImplementation((async (path: string) => path.includes("/directory")
    ? Array.from({ length: people }, (_, i) => ({ kind: "GROUP", id: `g${i}`, name: `Group ${i}`, email: `g${i}@x.test`, orgUnit: null }))
    : path.includes("/shares") ? { withMe: [], byMe: [] } : path.includes("/groups") ? more.groups?.() ?? [] : { items: [contact], total: 1 }) as typeof api.get);
  const me = { email: "me@x.test", locale: "en", timeZone, hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
  return render(<MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><ContactsPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
}

describe("ContactsPage (BUG-635)", () => {
  it("follows up tomorrow in the person's own time zone", async () => {
    const post = vi.spyOn(api, "post").mockImplementation((async () => ({})) as typeof api.post);
    const zones = ["Pacific/Kiritimati", "Etc/GMT+12"]; // 26 hours apart: never the same date
    const dates: string[] = [];
    for (const [i, zone] of zones.entries()) {
      const { unmount } = open(zone, 0);
      fireEvent.click(await screen.findByLabelText(/Follow up/));
      await waitFor(() => expect(post).toHaveBeenCalledTimes(i + 1));
      dates.push((post.mock.calls[i]![1] as { dueDate: string }).dueDate);
      unmount();
      vi.mocked(api.get).mockRestore();
    }
    expect(dates[0]).not.toBe(dates[1]);
  }, 30_000);

  it("says when the directory lists only the first entries", async () => {
    open("UTC", 200);
    fireEvent.click(screen.getByText("Organisation directory"));
    expect(await screen.findByText(/Search by name to find the others/)).toBeTruthy();
  }, 30_000);

  it("asks before the whole address book is merged (BUG-656)", async () => {
    const post = vi.spyOn(api, "post").mockImplementation((async () => 0) as typeof api.post);
    open("UTC", 0);
    fireEvent.click(await screen.findByText(en.contacts.manage));
    fireEvent.click(await screen.findByText(en.contacts.mergeDuplicates));
    await screen.findByText(en.contacts.mergeAsk);
    expect(post).not.toHaveBeenCalled();
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-confirm-btns .ant-btn-dangerous")!);
    await waitFor(() => expect(post).toHaveBeenCalledTimes(1));
  }, 30_000);

  it("keeps the name of a new group that could not be saved (BUG-673)", async () => {
    vi.spyOn(api, "post").mockRejectedValue(new Error("away"));
    open("UTC", 0);
    fireEvent.click(await screen.findByText(en.contacts.newGroup));
    fireEvent.change(await screen.findByLabelText(en.contacts.groupName), { target: { value: "Suppliers" } });
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-confirm-btns .ant-btn-primary")!);
    await screen.findByText(en.errors.generic);
    await new Promise((r) => setTimeout(r, 600)); // a closing dialog is gone by then
    expect((screen.queryByLabelText(en.contacts.groupName) as HTMLInputElement | null)?.value).toBe("Suppliers");
    expect(document.querySelector(".ant-zoom-leave")).toBeNull();
  }, 30_000);

  it("says how many contacts of a file were left out (BUG-702)", async () => {
    vi.spyOn(api, "form").mockImplementation((async () => ({ created: 2, merged: 0, skipped: 3 })) as typeof api.form);
    open("UTC", 0);
    await screen.findByText(en.contacts.manage);
    fireEvent.change(document.querySelector<HTMLInputElement>("input[type=file]")!, { target: { files: [new File(["x"], "c.vcf")] } });
    expect(await screen.findByText(/3 left out/)).toBeTruthy();
  }, 30_000);

  it("reads an import once: the file is not sent to the address of the page as well", async () => {
    const sent = vi.spyOn(XMLHttpRequest.prototype, "open").mockImplementation(() => undefined);
    vi.spyOn(XMLHttpRequest.prototype, "send").mockImplementation(() => undefined);
    vi.spyOn(XMLHttpRequest.prototype, "setRequestHeader").mockImplementation(() => undefined);
    const read = vi.spyOn(api, "form").mockImplementation((async () => ({ created: 1, merged: 0, skipped: 0 })) as typeof api.form);
    open("UTC", 0);
    await screen.findByText(en.contacts.manage);
    fireEvent.change(document.querySelector<HTMLInputElement>("input[type=file]")!, { target: { files: [new File(["x"], "c.vcf")] } });
    await waitFor(() => expect(read).toHaveBeenCalledTimes(1));
    await new Promise((r) => setTimeout(r, 100));
    expect(sent).not.toHaveBeenCalled();
  }, 30_000);

  it("counts the people of a group anew after an import into it", async () => {
    let members = 0;
    vi.spyOn(api, "form").mockImplementation((async () => { members = 5; return { created: 5, merged: 0, skipped: 0 }; }) as typeof api.form);
    open("UTC", 0, { groups: () => [{ id: "g1", name: "Suppliers", members }] });
    fireEvent.mouseDown(await screen.findByRole("combobox", { name: en.contacts.group }));
    fireEvent.click(await screen.findByText("Suppliers (0)"));
    fireEvent.change(document.querySelector<HTMLInputElement>("input[type=file]")!, { target: { files: [new File(["x"], "c.vcf")] } });
    expect((await screen.findAllByText("Suppliers (5)")).length).toBeGreaterThan(0);
  }, 30_000);

  it("shows the new photo of a contact who had one", async () => {
    URL.createObjectURL ??= () => "";
    URL.revokeObjectURL ??= () => undefined;
    vi.spyOn(URL, "createObjectURL").mockImplementation((b) => `blob:${(b as Blob).size}`);
    let photo = new Blob(["old"]);
    // The server lets the browser keep a photo for five minutes.
    const kept = new Map<string, Blob>();
    vi.spyOn(api, "blob").mockImplementation((async (path: string) => { if (!kept.has(path)) kept.set(path, photo); return kept.get(path)!; }) as typeof api.blob);
    vi.spyOn(api, "form").mockImplementation((async () => { photo = new Blob(["the new one"]); return true; }) as typeof api.form);
    vi.spyOn(api, "put").mockImplementation((async () => "c1") as typeof api.put);
    open("UTC", 0, { hasPhoto: true });
    await waitFor(() => expect(document.querySelector(".ant-avatar img")?.getAttribute("src")).toBe("blob:3"));
    fireEvent.click(screen.getByLabelText(en.contacts.edit));
    await screen.findByLabelText(en.contacts.nickname);
    const files = document.querySelectorAll<HTMLInputElement>("input[type=file]");
    fireEvent.change(files[files.length - 1]!, { target: { files: [new File(["x"], "p.png", { type: "image/png" })] } });
    await screen.findByText("p.png");
    fireEvent.click(document.querySelector<HTMLElement>(".ant-modal-footer .ant-btn-primary")!);
    await waitFor(() => expect(document.querySelector(".ant-avatar img")?.getAttribute("src")).toBe("blob:11"));
  }, 30_000);

  it("does not make up the year 2000 for a birthday without one (BUG-673)", () => {
    expect(withYear("--06-15", true, null)).toEqual("--06-15");
    expect(withYear("1987-06-15", true, null)).toEqual("--06-15");
    expect(withYear("--06-15", false, "1987")).toEqual("1987-06-15");
    expect(withYear("--06-15", false, null)).toBeNull();
  });
});
