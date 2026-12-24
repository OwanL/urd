import assert from "node:assert/strict";
import { describe, test } from "node:test";
import { deferred } from "../support/Deferred.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";
import { mockPreferences } from "../support/ChromeControlsSupport.ts";

const attention = viteBrowserFixture("AttentionSoundsFixture");

void describe("UI preferences", { concurrency: 3 }, () => {
  void test("Always animate defaults on, rolls back failed saves and syncs across tabs", async (t) => {
    const context = await attention.newContext(t, { reducedMotion: "reduce" });
    const mock = await mockPreferences(context);
    const page = await context.newPage();
    const url = await attention.url();
    const peer = await context.newPage();
    await Promise.all([page.goto(url), peer.goto(url)]);
    const motion = page.getByRole("checkbox", { name: "Always animate" });
    await page.locator("input:enabled").first().waitFor();
    assert.equal(await motion.isChecked(), true);
    await page.locator("html[data-reduced-motion] > body").waitFor({ state: "hidden" });

    await peer.locator("input:enabled").first().waitFor();
    const failure = deferred<void>();
    mock.nextFailure = failure.promise;
    try {
      await motion.uncheck();
      await page.locator("html[data-reduced-motion] > body").waitFor();
      assert.equal(await motion.isDisabled(), true);
    } finally {
      failure.resolve();
    }
    await page.getByRole("alert").waitFor();
    assert.equal(await motion.isChecked(), true);
    await page.locator("html[data-reduced-motion] > body").waitFor({ state: "hidden" });

    await motion.uncheck();
    await peer.locator("html[data-reduced-motion] > body").waitFor();
    const peerMotion = peer.getByRole("checkbox", { name: "Always animate" });
    assert.equal(await peerMotion.isChecked(), false);
  });
});
