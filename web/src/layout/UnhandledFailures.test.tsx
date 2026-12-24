import { act, render, screen } from "@testing-library/react";
import { App } from "antd";
import { describe, expect, it } from "vitest";
import { ApiError } from "../api/client";
import { UnhandledFailures } from "./UnhandledFailures";

/** The event the browser sends when a promise fails and nobody asked. */
const fails = (reason: unknown) => act(async () => {
  window.dispatchEvent(Object.assign(new Event("unhandledrejection"), { reason }));
});

describe("UnhandledFailures", () => {
  it("says so when a refused action has no handler of its own (BUG-602)", async () => {
    render(<App><UnhandledFailures /></App>);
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
});
