import assert from "node:assert/strict";
import test from "node:test";
import { deferred } from "../../support/Deferred.ts";
import { chatId, startMembershipHost } from "../WorkspaceMembershipHost.ts";

void test("returning to the page keeps working tabs grouped until their statuses replay", async (t) => {
  const active = chatId(1);
  const background = chatId(2);
  const host = await startMembershipHost(t, [active, background]);
  host.status(active, "running");
  host.status(background, "waiting");
  const { page, url } = await host.view(active);
  await page.goto(url);
  const working = page.getByRole("button", { name: "Working sessions: 2" });
  const attached = page.locator(".working-tab-slot").getByRole("tab");
  await Promise.all([working.waitFor(), attached.waitFor()]);

  const setHidden = (hidden: boolean) =>
    page.evaluate((hidden) => {
      Object.defineProperty(document, "hidden", { configurable: true, value: hidden });
      document.dispatchEvent(new Event("visibilitychange"));
    }, hidden);
  const registration = /\/api\/events\/[^/]+$/;
  const paused = page.waitForResponse(
    (response) =>
      registration.test(response.url()) && !response.request().postDataJSON().open.length,
  );
  await setHidden(true);
  await paused;
  host.status(background, "idle");

  const replay = deferred<void>();
  await page.route(registration, async (route) => {
    await replay.promise;
    await route.continue();
  });
  try {
    const resuming = page.waitForRequest(registration);
    await setHidden(false);
    await resuming;
    assert.ok(await working.isVisible());
    assert.equal(await page.locator(".chat-tabs [role=tab]").count(), 0);
    assert.match((await attached.getAttribute("aria-label")) ?? "", /Updates paused/);
  } finally {
    replay.resolve();
  }
  await page.getByRole("button", { name: "Working sessions: 1" }).waitFor();
  await page.locator(`.chat-tabs #tab-${background}`).waitFor();
});
