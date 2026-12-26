import { useState } from "react";
import { act, fireEvent, render, screen } from "@testing-library/react";
import { beforeEach, describe, expect, it } from "vitest";
import { CalendarFormatting } from "./CalendarFormatting";
import type { CalendarFormatRule, MailSettings } from "./settingsApi";
import "../../i18n";
import "../../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

const rule = (id: string, contains: string): CalendarFormatRule => ({ id, name: id, field: "SUBJECT", contains, color: "red", enabled: true });

/** The settings page with a slow server: `answer()` delivers what was saved. */
let answers: (() => void)[] = [];
/** What the server has, when that is not what the page read. */
let server: CalendarFormatRule[] | null = null;
const answer = () => answers.shift()!();
function Page({ first }: { first: CalendarFormatRule[] }) {
  const [saved, setSaved] = useState(first);
  return <CalendarFormatting s={{ calendarFormatting: saved } as MailSettings} save={(p) => {
    const change: Partial<MailSettings> = typeof p === "function" ? (p as (now: MailSettings) => Partial<MailSettings>)({ calendarFormatting: server ?? saved } as MailSettings) : p;
    const sent = change.calendarFormatting!.map((r) => ({ ...r }));
    if (server) server = sent;
    answers.push(() => setSaved(sent));
  }} />;
}
const names = () => screen.getAllByLabelText<HTMLInputElement>("Rule name").map((x) => x.value);
const texts = () => screen.getAllByLabelText<HTMLInputElement>("Contains").map((x) => x.value);

describe("CalendarFormatting", () => {
  beforeEach(() => { answers = []; server = null; });

  it("keeps what is typed while the field before it is being saved (BUG-762)", () => {
    render(<Page first={[rule("one", "standup")]} />);
    const name = screen.getByLabelText("Rule name");
    fireEvent.change(name, { target: { value: "Daily" } });
    fireEvent.blur(name);
    fireEvent.change(screen.getByLabelText("Contains"), { target: { value: "standup meeting" } });
    act(() => answer());
    expect(names()).toEqual(["Daily"]);
    expect(texts()).toEqual(["standup meeting"]);
  }, 30_000);

  it("keeps a second change when the first one's answer comes after it (BUG-762)", () => {
    render(<Page first={[rule("one", "standup"), rule("two", "lunch")]} />);
    for (const [i, name] of ["Daily", "Food"].entries()) {
      const field = screen.getAllByLabelText("Rule name")[i]!;
      fireEvent.change(field, { target: { value: name } });
      fireEvent.blur(field);
    }
    act(() => answer());
    expect(names()).toEqual(["Daily", "Food"]);
    act(() => answer());
    expect(names()).toEqual(["Daily", "Food"]);
  }, 30_000);

  it("keeps a new rule without text when another rule is changed, and a deleted one stays away (BUG-762)", () => {
    render(<Page first={[rule("one", "standup"), rule("two", "lunch")]} />);
    fireEvent.click(document.querySelector<HTMLElement>(".anticon-plus")!.closest("button")!);
    expect(texts()).toEqual(["standup", "lunch", ""]);
    fireEvent.click(screen.getAllByRole("switch")[0]!);
    act(() => answer());
    expect(texts()).toEqual(["standup", "lunch", ""]);
    fireEvent.click(document.querySelectorAll<HTMLElement>(".anticon-delete")[1]!.closest("button")!);
    act(() => answer());
    expect(texts()).toEqual(["standup", ""]);
  }, 30_000);

  it("leaves the rules made or changed on another device alone", () => {
    server = [rule("one", "stand-up"), rule("two", "lunch"), rule("phone", "gym")];
    render(<Page first={[rule("one", "standup"), rule("two", "lunch")]} />);
    fireEvent.click(document.querySelectorAll<HTMLElement>(".anticon-delete")[1]!.closest("button")!);
    expect(server.map((r) => r.contains)).toEqual(["stand-up", "gym"]);
    act(() => answer());
    expect(texts()).toEqual(["stand-up", "gym"]);
  }, 30_000);

  it("saves nothing when a field is left as it was", () => {
    render(<Page first={[rule("one", "standup")]} />);
    fireEvent.blur(screen.getByLabelText("Rule name"));
    fireEvent.blur(screen.getByLabelText("Contains"));
    expect(answers).toEqual([]);
  }, 30_000);
});
