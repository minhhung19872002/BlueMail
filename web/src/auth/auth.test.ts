import { beforeEach, describe, expect, it, vi } from "vitest";

const cfg = { identityUrl: "", apiBase: "", auth: "bff" as "bff" | "oidc" };
vi.mock("../config", () => ({ config: () => cfg }));

import { claimsDemand, CsrfHeader, requestHeaders } from "./auth";

describe("BlueID sign-in through the server (docs/13 3.3)", () => {
  beforeEach(() => {
    cfg.auth = "bff";
  });

  it("reads the claims demand of insufficient_claims only", () => {
    expect(claimsDemand('Bearer error="insufficient_claims", claims="eyJhY2Nlc3NfdG9rZW4iOnt9fQ"')).toBe("eyJhY2Nlc3NfdG9rZW4iOnt9fQ");
    expect(claimsDemand('Bearer error="invalid_token"')).toBeNull();
    expect(claimsDemand(null)).toBeNull();
    expect(claimsDemand('Bearer error="insufficient_claims", claims="<script>"')).toBeNull();
  });

  it("sends no token and adds the CSRF header on writes only", async () => {
    expect(await requestHeaders("GET")).toEqual({});
    expect(await requestHeaders("post")).toEqual({ [CsrfHeader]: "1" });
    expect(await requestHeaders("DELETE")).toEqual({ [CsrfHeader]: "1" });
  });
});
