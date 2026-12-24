import { describe, expect, it } from "vitest";
import i18n from "../i18n";
import { ApiError } from "./client";
import { failureText } from "./failure";

describe("failureText", () => {
  it("gives the server's reason, never an empty text (BUG-603)", () => {
    const t = i18n.t.bind(i18n);
    expect(failureText(new ApiError(409, "label_exists", "A label with this name already exists here."), t)).toBe("A label with this name already exists here.");
    expect(failureText(new ApiError(400, "validation_failed", "Check the fields.", [{ field: "html", code: "too_long", message: "This is too long." }]), t))
      .toBe("This is too long.");
    expect(failureText(new ApiError(0, "x", ""), t)).toBe("That didn't work. Please try again.");
    expect(failureText(new TypeError("Failed to fetch"), t)).toBe("That didn't work. Please try again.");
  });
});
