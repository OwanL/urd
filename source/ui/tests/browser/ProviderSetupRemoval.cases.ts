import assert from "node:assert/strict";
import { test } from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("ProviderSetupRemovalFixture");

void test("removes an unfinished provider setup after confirmation", async (t) => {
  const page = await fixture.newPage(t, { viewport: { width: 720, height: 700 } });
  await page.route("**/api/profile-secrets", (route) =>
    route.fulfill({ json: { state: "available", message: null } }),
  );
  await page.goto(await fixture.url());

  const remove = page.getByRole("button", { name: "Remove saved setup for OpenAI" });
  await remove.waitFor();
  await remove.click();

  const confirmation = page.getByRole("group", { name: "Confirm connection change" });
  assert.match((await confirmation.textContent()) ?? "", /Remove unfinished setup for “OpenAI”/);
  await page.getByRole("button", { name: "Confirm setup removal" }).click();

  assert.equal(
    await page.getByRole("status", { name: "Saved connection count" }).textContent(),
    "0",
  );
  assert.equal(await remove.count(), 0);
});
