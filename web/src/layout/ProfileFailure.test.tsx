import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { ApiError } from "../api/client";
import { signOut } from "../auth/auth";
import en from "../i18n/locales/en.json";
import { ProfileFailure } from "./ProfileFailure";
import "../i18n";
import "../testCleanup";

vi.mock("../auth/auth", async (original) => ({ ...(await original<typeof import("../auth/auth")>()), signOut: vi.fn(async () => undefined) }));

describe("when the app cannot open", () => {
  it("a refusal says why and offers to sign out (BUG-648)", () => {
    render(<ProfileFailure error={new ApiError(403, "tenant_suspended", "This organisation is suspended.")} />);
    expect(screen.getByText("This organisation is suspended.")).toBeTruthy();
    fireEvent.click(screen.getByText(en.nav.signOut));
    expect(signOut).toHaveBeenCalled();
  }, 30_000);

  it("any other failure asks to reload", () => {
    render(<ProfileFailure error={new Error("x")} />);
    expect(screen.getByText(en.errors.loadProfile)).toBeTruthy();
  }, 30_000);
});
