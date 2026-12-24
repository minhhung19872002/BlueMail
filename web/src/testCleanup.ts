import { cleanup } from "@testing-library/react";
import { afterEach } from "vitest";

// Imported by tests that render: takes the page away after each test and lets React finish. Work left over ran after the test
// environment was gone ("window is not defined") and failed the build now and then.
afterEach(async () => {
  cleanup();
  await new Promise((done) => setTimeout(done, 50));
});
