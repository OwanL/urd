import assert from "node:assert/strict";
import { test } from "node:test";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("FeedbackRowsFixture");

void test("uncertain provider operations use warnings; rejected operations use alerts", async (t) => {
  const page = await fixture.newPage(t);
  await page.goto(await fixture.url());
  const feedback = page.locator(".provider-settings-feedback");
  assert.match((await feedback.locator(".warning-row").textContent()) ?? "", /outcome uncertain/);
  assert.equal(await feedback.getByRole("alert").count(), 0);
  await feedback.getByRole("button", { name: /I reviewed the state/ }).click();
  assert.match((await feedback.getByRole("alert").textContent()) ?? "", /Add connection rejected/);
  assert.equal(await feedback.locator(".warning-row").count(), 0);
  const handoff = page.locator(".workspace-error[role=alert]");
  assert.match((await handoff.textContent()) ?? "", /Open failed/);
  assert.equal(await handoff.getByRole("button", { name: "Retry" }).count(), 1);
});
