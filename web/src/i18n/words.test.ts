import { expect, it } from "vitest";
import vi from "./locales/vi.json";

it("quick steps have a Vietnamese name", () => {
  expect(JSON.stringify(vi.quickSteps)).not.toMatch(/quick step/i);
});
