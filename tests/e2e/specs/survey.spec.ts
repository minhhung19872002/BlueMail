import { expect, test } from "@playwright/test";
import { expectNoHorizontalScroll, isPhone, signIn } from "./helpers";

// P-MAIL-28: "would you recommend BlueMail?". Whether to ask is the server's (once in 90 days, integration tests), so its answer is
// given here; the page, its place and its size are real.
test("The survey question is a line at the top that covers nothing and goes away with an answer", async ({ page }, info) => {
  await signIn(page, "minh.jensen@bluemail.test");
  await page.clock.install();
  await page.route("**/api/v1/me/survey/ask", (r) => r.fulfill({ json: { data: { ask: true } } }));
  await page.route("**/api/v1/me/survey", (r) => r.fulfill({ json: { data: {} } }));
  await page.reload();
  await expect(page.locator("main")).toBeVisible();
  const question = page.getByRole("status").filter({ hasText: "Bạn có muốn giới thiệu BlueMail cho đồng nghiệp không?" });
  await expect(question).toBeHidden();
  await page.clock.fastForward(5 * 60_000 + 1000);
  await expect(question).toBeVisible();
  await expectNoHorizontalScroll(page);
  for (const n of [0, 10]) await expect(question.getByRole("button", { name: `${n} trên 10`, exact: true })).toBeInViewport({ ratio: 1 });
  // Big enough for a finger (it was 20 px high).
  expect((await question.getByRole("button", { name: "5 trên 10" }).boundingBox())!.height).toBeGreaterThanOrEqual(isPhone(page) ? 40 : 32);
  if (process.env.BM_SHOTS) await page.screenshot({ path: `${process.env.BM_SHOTS}/survey-${info.project.name}.png` });
  const sent = page.waitForRequest((r) => r.url().endsWith("/api/v1/me/survey"));
  await question.getByRole("button", { name: "9 trên 10", exact: true }).click();
  expect((await sent).postDataJSON()).toEqual({ score: 9 });
  await expect(question).toBeHidden();
});
