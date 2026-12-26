import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { TasksPage } from "./TasksPage";
import type { TaskItem } from "./tasksApi";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

afterEach(() => vi.restoreAllMocks());

const task: TaskItem = {
  id: "t1", title: "Quote", notes: null, dueDate: null, important: false, completedAt: null, messageId: null, threadId: null, createdAt: "2026-12-24T02:00:00Z", category: null,
  assignedTo: null, assignedBy: null, reminderAt: null, recurrence: null, steps: [], startDate: null, status: null, percentComplete: 0,
};

async function open(tasks: TaskItem[]) {
  vi.spyOn(api, "get").mockImplementation((async (path: string) => path.includes("/conversations")
    ? { items: [{ threadId: "c1", subject: "Flagged", participants: [] }], nextCursor: "next", total: 180, totalExact: true, sort: "date" } : path.includes("/tasks") ? tasks : []) as typeof api.get);
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
  render(
    <MemoryRouter><QueryClientProvider client={new QueryClient()}><App><MeContext.Provider value={me}><TasksPage /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
  return screen.findByLabelText("Add a task");
}

describe("TasksPage", () => {
  it("adds a task once when Enter is pressed twice, and gives the text back when that fails (BUG-632)", async () => {
    let fail: (e: Error) => void = () => undefined;
    const post = vi.spyOn(api, "post").mockImplementation((() => new Promise((_, reject) => { fail = reject; })) as typeof api.post);
    const input = await open([]);
    fireEvent.change(input, { target: { value: "Call An" } });
    for (let i = 0; i < 2; i++) {
      fireEvent.keyDown(input, { key: "Enter", keyCode: 13 });
      fireEvent.keyUp(input, { key: "Enter", keyCode: 13 });
    }
    expect(post).toHaveBeenCalledTimes(1);
    fail(new Error("offline"));
    await waitFor(() => expect((input as HTMLInputElement).value).toBe("Call An"));
  }, 30_000);

  it("saves what was typed before the task is assigned (BUG-633)", async () => {
    const calls: string[] = [];
    vi.spyOn(api, "patch").mockImplementation((async (path: string, body: unknown) => { calls.push(`PATCH ${path} ${JSON.stringify(body)}`); return task; }) as typeof api.patch);
    vi.spyOn(api, "post").mockImplementation((async (path: string) => { calls.push(`POST ${path}`); return task; }) as typeof api.post);
    await open([task]);
    fireEvent.click(await screen.findByText("Quote"));
    fireEvent.change(await screen.findByDisplayValue("Quote"), { target: { value: "Quote for An" } });
    fireEvent.click(screen.getByText("Assign task"));
    fireEvent.change(await screen.findByLabelText("Colleague's email address"), { target: { value: "an@x.test" } });
    fireEvent.click(within(document.querySelector<HTMLElement>(".ant-modal-footer")!).getByText("OK"));
    await waitFor(() => expect(calls).toHaveLength(2));
    expect(calls[0]).toContain("Quote for An");
    expect(calls[1]).toContain("assign");
  }, 30_000);

  it("a step that could not be added is back in its box", async () => {
    vi.spyOn(api, "patch").mockImplementation((async () => { throw new Error("offline"); }) as typeof api.patch);
    await open([task]);
    fireEvent.click(await screen.findByText("Quote"));
    const box = await screen.findByLabelText<HTMLInputElement>(en.tasks.steps.add);
    fireEvent.change(box, { target: { value: "Ask for the price" } });
    fireEvent.keyDown(box, { key: "Enter", keyCode: 13 });
    await screen.findByText(en.errors.actionFailed);
    expect(box.value).toBe("Ask for the price");
  }, 30_000);

  it("a task that cannot be saved is not assigned, and its form shows why", async () => {
    const patch = vi.spyOn(api, "patch");
    const post = vi.spyOn(api, "post");
    await open([task]);
    fireEvent.click(await screen.findByText("Quote"));
    fireEvent.change(await screen.findByDisplayValue("Quote"), { target: { value: "" } });
    fireEvent.click(screen.getByText("Assign task"));
    fireEvent.change(await screen.findByLabelText("Colleague's email address"), { target: { value: "an@x.test" } });
    fireEvent.click(within(document.querySelector<HTMLElement>(".ant-modal-footer")!).getByText("OK"));
    await waitFor(() => expect(screen.queryByLabelText("Colleague's email address")).toBeNull());
    expect(screen.queryByText(en.errors.actionFailed)).toBeNull();
    await screen.findByText(en.tasks.fields.titleRequired);
    expect(patch).not.toHaveBeenCalled();
    expect(post).not.toHaveBeenCalled();
  }, 30_000);

  it("keeps every step ticked while the answer to the first is on its way", async () => {
    const answers: (() => void)[] = [];
    const patch = vi.spyOn(api, "patch").mockImplementation(((_: string, body: { steps: TaskItem["steps"] }) =>
      new Promise((resolve) => { answers.push(() => resolve({ ...task, steps: body.steps })); })) as unknown as typeof api.patch);
    const steps = ["Ask", "Write", "Send"].map((title) => ({ id: title, title, done: false }));
    await open([{ ...task, steps }]);
    fireEvent.click(await screen.findByText("Quote"));
    const box = (title: string) => screen.getByLabelText<HTMLInputElement>(`Done: ${title}`);
    await screen.findByLabelText("Done: Ask");
    fireEvent.click(box("Ask"));
    fireEvent.click(box("Write"));
    await waitFor(() => expect(answers.length).toBeGreaterThan(0));
    answers.shift()!();
    await new Promise((r) => setTimeout(r, 50));
    expect(box("Write").checked).toBe(true);
    fireEvent.click(box("Send"));
    await waitFor(async () => {
      while (answers.length > 0) { answers.shift()!(); await new Promise((r) => setTimeout(r, 20)); }
      expect((patch.mock.calls.at(-1)![1] as { steps: TaskItem["steps"] }).steps.map((s) => s.done)).toEqual([true, true, true]);
    });
    expect(["Ask", "Write", "Send"].map((s) => box(s).checked)).toEqual([true, true, true]);
  }, 30_000);

  it("offers the end of a repeating task a month after it is due", async () => {
    await open([{ ...task, dueDate: "2031-05-06" }]);
    fireEvent.click(await screen.findByText("Quote"));
    fireEvent.mouseDown(await screen.findByRole("combobox", { name: "Repeat" }));
    fireEvent.click([...document.querySelectorAll(".ant-select-item-option-content")].find((x) => x.textContent === "Custom…")!);
    fireEvent.click(await screen.findByRole("radio", { name: "End by" }));
    expect(screen.getAllByLabelText<HTMLInputElement>("End by").map((x) => x.value)).toContain("2031-06-06");
  }, 30_000);

  it("says when only some of the flagged mail is listed (BUG-634)", async () => {
    await open([]);
    fireEvent.click(screen.getByText("Flagged email"));
    await screen.findByText("Flagged");
    expect(screen.getByText(/Only the newest 1 of 180/)).toBeTruthy();
  }, 30_000);
});

it("shows when it reminds like every other time, not as a code (2026-12-31 09:00)", async () => {
  await open([{ ...task, reminderAt: "2026-12-31T09:00:00Z" }]);
  expect((await screen.findByText(/Dec 31, 2026/)).textContent).toMatch(/9:00\sAM/);
}, 30_000);

it("flagged mail that could not be marked done is not left ticked", async () => {
  vi.spyOn(api, "post").mockRejectedValue(new Error("away"));
  await open([]);
  fireEvent.click(screen.getByText(en.tasks.views.flagged));
  const box = await screen.findByLabelText<HTMLInputElement>(en.tasks.markDone.replace("{title}", "Flagged"));
  fireEvent.click(box);
  await screen.findByText(en.errors.actionFailed);
  expect(box.checked).toBe(false);
}, 30_000);
