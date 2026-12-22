import assert from "node:assert/strict";
import { describe, test } from "node:test";
import { deferred } from "../support/Deferred.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";
import { mockPreferences } from "../support/ChromeControlsSupport.ts";

const attention = viteBrowserFixture("AttentionSoundsFixture");

void describe("UI preferences", { concurrency: 3 }, () => {
  void test("motion rolls back a failed save and syncs successful saves across tabs", async (t) => {
    const context = await attention.newContext(t, { reducedMotion: "reduce" });
    const mock = await mockPreferences(context);
    const page = await context.newPage();
    const url = await attention.url();
    const peer = await context.newPage();
    await Promise.all([page.goto(url), peer.goto(url)]);
    const motion = page.getByRole("checkbox", { name: "Always animate" });
    assert.equal(await motion.isChecked(), false);
    await page.locator("html[data-reduced-motion] > body").waitFor();

    await peer.locator("input:enabled").first().waitFor();
    const failure = deferred<void>();
    mock.nextFailure = failure.promise;
    try {
      await motion.check();
      await page.locator("html[data-reduced-motion] > body").waitFor({ state: "hidden" });
      assert.equal(await motion.isDisabled(), true);
    } finally {
      failure.resolve();
    }
    await page.getByRole("alert").waitFor();
    assert.equal(await motion.isChecked(), false);
    await page.locator("html[data-reduced-motion] > body").waitFor();

    await motion.check();
    await peer.locator("html[data-reduced-motion] > body").waitFor({ state: "hidden" });
    const peerMotion = peer.getByRole("checkbox", { name: "Always animate" });
    assert.equal(await peerMotion.isChecked(), true);
  });
});
