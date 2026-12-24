import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api } from "../../api/client";
import type { Me } from "../../api/types";
import en from "../../i18n/locales/en.json";
import { MeContext } from "../../session";
import { mailKeys } from "./mailApi";
import { QuickStepsMenu } from "./QuickSteps";
import "../../i18n";
import "../../testCleanup";

afterEach(() => vi.restoreAllMocks());

describe("QuickStepsMenu", () => {
  it("draws the lists again when a later action fails: the first ones were done (BUG-657)", async () => {
    vi.spyOn(api, "get").mockResolvedValue({ quickSteps: [{ id: "s1", name: "Done", actions: [{ action: "markRead", labelId: null }, { action: "archive", labelId: null }] }],
      theme: "SYSTEM", density: "DEFAULT", readingPane: "RIGHT", textSize: "MEDIUM" });
    const post = vi.spyOn(api, "post").mockResolvedValueOnce({}).mockRejectedValueOnce(new Error("no connection"));
    const client = new QueryClient();
    const again = vi.spyOn(client, "invalidateQueries");
    const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1, permissions: [], domains: [] } as unknown as Me;
    render(<MemoryRouter><QueryClientProvider client={client}><App><MeContext.Provider value={me}>
      <QuickStepsMenu rows={{ threadIds: ["t1"] } as never} labels={[]} onLeft={() => undefined} /></MeContext.Provider></App></QueryClientProvider></MemoryRouter>);
    await waitFor(() => expect(api.get).toHaveBeenCalled());
    fireEvent.click(screen.getByLabelText(en.quickSteps.title));
    fireEvent.click(await screen.findByText("Done"));
    await screen.findByText(en.errors.actionFailed);
    expect(post).toHaveBeenCalledTimes(2);
    await waitFor(() => expect(again).toHaveBeenCalledWith({ queryKey: mailKeys.lists }));
  }, 30_000);
});
