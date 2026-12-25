import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api, ApiError } from "../../api/client";
import type { Me } from "../../api/types";
import { MeContext } from "../../session";
import { InviteCard } from "./InviteCard";
import "../../i18n";
import "../../testCleanup";

afterEach(() => vi.restoreAllMocks());

const invite = {
  method: "REQUEST", uid: "u", sequence: 0, summary: "Budget", location: null, description: null, start: "2026-12-28T02:00:00Z", end: "2026-12-28T03:00:00Z", allDay: false, timeZone: null,
  recurring: false, organizer: { name: "An", address: "an@x.test", response: null }, attendees: [], attendeeCount: 1, cancelled: false, iAmOrganizer: false, canRespond: true, myResponse: null,
  respondedAt: null, proposedBy: null, proposalAccepted: false, occurrence: null, proposalDeclined: false,
};

function show(qc: QueryClient) {
  const me = { email: "me@x.test", locale: "en", timeZone: "UTC", hourCycle: null, weekStart: 1 } as unknown as Me;
  render(<QueryClientProvider client={qc}><App><MeContext.Provider value={me}><InviteCard messageId="m1" /></MeContext.Provider></App></QueryClientProvider>);
}

describe("InviteCard (BUG-623)", () => {
  it("says when the invitation could not be loaded", async () => {
    const get = vi.spyOn(api, "get").mockRejectedValue(new ApiError(500, "internal", "Trouble"));
    show(new QueryClient({ defaultOptions: { queries: { retry: false } } }));
    const again = await screen.findByText("Try again");
    get.mockResolvedValue(invite);
    fireEvent.click(again);
    await screen.findByText("Budget");
  }, 30_000);

  it("an invitation changed since says so and cannot be answered (BUG-728)", async () => {
    vi.spyOn(api, "get").mockResolvedValue({ ...invite, canRespond: false, outdated: true });
    show(new QueryClient());
    await screen.findByText(/has changed or cancelled this meeting since/);
    expect(screen.queryAllByLabelText(/How to send/)).toHaveLength(0);
  }, 30_000);

  it("keeps the note when it could not be sent, and refreshes the calendar when it was", async () => {
    vi.spyOn(api, "get").mockResolvedValue(invite);
    const post = vi.spyOn(api, "post").mockRejectedValueOnce(new ApiError(500, "internal", "Trouble")).mockResolvedValue({ ...invite, myResponse: "ACCEPTED" });
    const qc = new QueryClient();
    const refreshed = vi.spyOn(qc, "invalidateQueries");
    show(qc);
    fireEvent.mouseEnter((await screen.findAllByLabelText(/How to send/))[0]!.closest("button") ?? screen.getAllByLabelText(/How to send/)[0]!);
    fireEvent.click(await screen.findByText("Edit the response before sending"));
    const box = await screen.findByRole("textbox", { hidden: true });
    fireEvent.change(box, { target: { value: "Ten minutes late" } });
    const send = () => fireEvent.click(document.querySelector(".ant-modal-footer .ant-btn-primary")!);
    send();
    await waitFor(() => expect(post).toHaveBeenCalledTimes(1));
    await screen.findByText("Trouble");
    expect(screen.getByDisplayValue("Ten minutes late")).toBeTruthy();
    await waitFor(() => expect(document.querySelector(".ant-modal-footer .ant-btn-loading")).toBeNull());
    send();
    await waitFor(() => expect(refreshed).toHaveBeenCalledWith({ queryKey: ["calendar"] }));
    expect(post.mock.calls[1]![1]).toMatchObject({ response: "ACCEPTED", comment: "Ten minutes late" });
  }, 30_000);
});
