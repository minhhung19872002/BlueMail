import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import en from "../i18n/locales/en.json";
import { AskAfter, SurveyBar, surveyApi } from "./SurveyBar";
import "../i18n";
import "../testCleanup";

let visible: DocumentVisibilityState = "visible";
beforeEach(() => { visible = "visible"; vi.spyOn(document, "visibilityState", "get").mockImplementation(() => visible); vi.useFakeTimers({ shouldAdvanceTime: true }); });
afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); });

const pass = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms));

describe("SurveyBar (P-MAIL-28)", () => {
  it("asks after a while on a page somebody looks at, and sends the number", async () => {
    const ask = vi.spyOn(surveyApi, "ask").mockResolvedValue({ ask: true });
    const answer = vi.spyOn(surveyApi, "answer").mockResolvedValue(undefined);
    visible = "hidden";
    render(<App><SurveyBar /></App>);
    await pass(AskAfter);
    expect(ask).not.toHaveBeenCalled();
    visible = "visible";
    await pass(60_000);
    expect(ask).toHaveBeenCalledTimes(1);
    fireEvent.click(await screen.findByRole("button", { name: en.survey.score.replace("{n}", "10") }));
    expect(answer).toHaveBeenCalledWith(10);
    await waitFor(() => expect(screen.queryByText(en.survey.question)).toBeNull());
  });

  it.each([["no", () => Promise.resolve({ ask: false })], ["no answer", () => Promise.reject(new Error("offline"))]])("shows nothing on %s", async (_, result) => {
    const ask = vi.spyOn(surveyApi, "ask").mockImplementation(result);
    render(<App><SurveyBar /></App>);
    await pass(AskAfter);
    expect(ask).toHaveBeenCalledTimes(1);
    expect(screen.queryByText(en.survey.question)).toBeNull();
  });
});
