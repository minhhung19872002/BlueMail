import { QueryClient, QueryClientProvider, useQuery } from "@tanstack/react-query";
import { act, render, screen, waitFor } from "@testing-library/react";
import { App } from "antd";
import { describe, expect, it, vi } from "vitest";
import { ApiError } from "../api/client";
import { UnhandledFailures } from "./UnhandledFailures";
import "../i18n";
import "../testCleanup";

/** The event the browser sends when a promise fails and nobody asked. */
const fails = (reason: unknown) => act(async () => {
  window.dispatchEvent(Object.assign(new Event("unhandledrejection"), { reason }));
});

describe("UnhandledFailures", () => {
  it("says so when a refused action has no handler of its own (BUG-602)", async () => {
    render(<QueryClientProvider client={new QueryClient()}><App><UnhandledFailures /></App></QueryClientProvider>);
    await fails(new ApiError(401, "unauthenticated", "Signed out"));
    await fails(new Error("a mistake in the page"));
    await fails(new TypeError("Failed to fetch dynamically imported module: /MailEditor.js"));
    expect(document.querySelector(".ant-message-error")).toBeNull();

    await fails(new ApiError(409, "too_late_to_undo", "Too late to undo"));
    expect(await screen.findByText("Too late to undo")).toBeTruthy();
    await fails(new TypeError("Failed to fetch"));
    expect(document.querySelectorAll(".ant-message-error")).toHaveLength(1);
    expect(screen.queryByText("Too late to undo")).toBeNull();
  });

  it("says so when part of a page could not be loaded (BUG-604)", async () => {
    const answer = { status: 404 };
    const load = vi.fn(() => Promise.reject(new ApiError(answer.status, "x", "x")));
    function List({ of }: { of: string }) {
      return <ul data-testid={of}>{useQuery<string[]>({ queryKey: [of], queryFn: load, retry: false }).data?.map((x) => <li key={x}>{x}</li>)}</ul>;
    }
    const page = (of: string) => <QueryClientProvider client={qc}><App><UnhandledFailures /><List of={of} /></App></QueryClientProvider>;
    const qc = new QueryClient();
    const { rerender } = render(page("missing"));
    await waitFor(() => expect(qc.getQueryState(["missing"])?.status).toBe("error"));
    expect(document.querySelector(".ant-message-warning")).toBeNull();
    answer.status = 500;
    rerender(page("holds"));
    expect(await screen.findByText("Part of this page could not be loaded, so it may be incomplete. Try again in a moment.")).toBeTruthy();
  });
});
