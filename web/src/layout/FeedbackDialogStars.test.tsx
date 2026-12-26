import { act, fireEvent, render, screen } from "@testing-library/react";
import { App } from "antd";
import { expect, it } from "vitest";
import { feedbackEvent, FeedbackDialog } from "./FeedbackDialog";
import en from "../i18n/locales/en.json";
import "../i18n";
import "../testCleanup";

window.matchMedia ??= ((query: string) => ({ matches: false, media: query, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;

it("says how many stars each star is", async () => {
  render(<App><FeedbackDialog pathname="/mail/inbox" /></App>);
  act(() => { window.dispatchEvent(new Event(feedbackEvent)); });
  expect(await screen.findByRole("radio", { name: /^1 of 5 stars/ })).toBeTruthy();
  expect(screen.getByRole("radio", { name: /^5 of 5 stars/ })).toBeTruthy();
}, 30_000);

it("asks for a text without an error of the page", async () => {
  const lost: unknown[] = [];
  const on = (e: unknown) => { lost.push(e); };
  process.on("unhandledRejection", on);
  try {
    render(<App><FeedbackDialog pathname="/mail/inbox" /></App>);
    act(() => { window.dispatchEvent(new Event(feedbackEvent)); });
    fireEvent.click(await screen.findByText(en.feedback.send));
    await screen.findByText(en.feedback.textRequired);
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(lost).toEqual([]);
  } finally {
    process.off("unhandledRejection", on);
  }
}, 30_000);
