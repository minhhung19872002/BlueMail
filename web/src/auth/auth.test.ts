import { describe, expect, it, vi } from "vitest";

const cfg = { apiBase: "", blueIdPortal: "https://id.blue.test:54443/" };
vi.mock("../config", () => ({ config: () => cfg }));

const wipe = vi.fn(() => Promise.resolve());
vi.mock("../offline/instance", () => ({ offlineMail: { wipe: () => wipe() } }));

import { claimsDemand, CsrfHeader, requestHeaders, signOut } from "./auth";
import { rememberSearch } from "../modules/mail/search";

describe("BlueID sign-in through the server (docs/13 3.3)", () => {
  it("reads the claims demand of insufficient_claims only", () => {
    expect(claimsDemand('Bearer error="insufficient_claims", claims="eyJhY2Nlc3NfdG9rZW4iOnt9fQ"')).toBe("eyJhY2Nlc3NfdG9rZW4iOnt9fQ");
    expect(claimsDemand('Bearer error="invalid_token"')).toBeNull();
    expect(claimsDemand(null)).toBeNull();
    expect(claimsDemand('Bearer error="insufficient_claims", claims="<script>"')).toBeNull();
  });

  it("leaves no searches on the device after signing out (BUG-531)", async () => {
    vi.stubGlobal("location", { assign: vi.fn() });
    rememberSearch("mb-1", "luong thang 12");
    localStorage.setItem("tus::fp::1", '{"metadata":{"filename":"bang luong.xlsx"}}'); // an upload that did not finish
    localStorage.setItem("other", "stays");
    void signOut();
    await vi.waitFor(() => expect(window.location.assign).toHaveBeenCalledWith("/signout"));
    expect(Object.keys(localStorage)).toEqual(["other"]);
    vi.unstubAllGlobals();
  });

  it("sends no token and adds the CSRF header on writes only", async () => {
    expect(await requestHeaders("GET")).toEqual({});
    expect(await requestHeaders("post")).toEqual({ [CsrfHeader]: "1" });
    expect(await requestHeaders("DELETE")).toEqual({ [CsrfHeader]: "1" });
  });
});
