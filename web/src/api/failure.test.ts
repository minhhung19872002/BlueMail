import { describe, expect, it } from "vitest";
import { ApiError } from "./client";

describe("a refused field", () => {
  const field = { field: "html", code: "vacation_no_message", message: "Write the auto-reply message first." };

  it("is told by its own reason: most pages show the title, which only said that some fields are not valid (BUG-644)", () => {
    expect(new ApiError(400, "validation_failed", "Some fields are not valid.", [field]).title).toBe(field.message);
    expect(new ApiError(400, "validation_failed", "Some fields are not valid.", [field]).message).toBe(field.message);
  });

  it("keeps the title when there is no reason, or when the refusal is about something else", () => {
    expect(new ApiError(400, "validation_failed", "Some fields are not valid.").title).toBe("Some fields are not valid.");
    expect(new ApiError(400, "validation_failed", "Some fields are not valid.", [{ ...field, message: "" }]).title).toBe("Some fields are not valid.");
    expect(new ApiError(409, "export_running", "An export is running.", [field]).title).toBe("An export is running.");
  });
});
