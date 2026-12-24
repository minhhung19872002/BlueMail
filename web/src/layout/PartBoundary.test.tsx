import { render, screen } from "@testing-library/react";
import { lazy, Suspense } from "react";
import { describe, expect, it, vi } from "vitest";
import "../i18n";
import { PartBoundary } from "./PartBoundary";
import "../testCleanup";

describe("PartBoundary (BUG-535)", () => {
  it("keeps the rest of the page when a part cannot be loaded, and lets the person go elsewhere", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    const Gone = lazy(() => Promise.reject<{ default: () => null }>(new TypeError("Failed to fetch dynamically imported module")));
    const page = (at: string) => (
      <div>
        <PartBoundary at={at}><Suspense fallback="…">{at === "/calendar" ? <Gone /> : <p>mail list</p>}</Suspense></PartBoundary>
        <p>the letter being written</p>
      </div>
    );
    const { rerender } = render(page("/calendar"));
    expect(await screen.findByRole("button", {}, { timeout: 30_000 })).toBeTruthy();
    expect(screen.getByText("the letter being written")).toBeTruthy();
    rerender(page("/mail"));
    expect(screen.getByText("mail list")).toBeTruthy();
  }, 30_000);
});
