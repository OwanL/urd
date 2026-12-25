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
    const motion = page.getByRole("switch", { name: "Always animate" });
    await page.getByRole("switch", { name: "Always animate", disabled: false }).waitFor();
    assert.equal(await motion.getAttribute("aria-checked"), "true");
    await page.locator("html[data-reduced-motion] > body").waitFor({ state: "hidden" });

    await peer.getByRole("switch", { name: "Always animate", disabled: false }).waitFor();
    const failure = deferred<void>();
    mock.nextFailure = failure.promise;
    try {
      await motion.click();
      await page.locator("html[data-reduced-motion] > body").waitFor();
      assert.equal(await motion.isDisabled(), true);
      assert.equal(await motion.getAttribute("aria-busy"), "true");
    } finally {
      failure.resolve();
    }
    await page.getByRole("alert").waitFor();
    assert.equal(await motion.getAttribute("aria-checked"), "true");
    await page.locator("html[data-reduced-motion] > body").waitFor({ state: "hidden" });

    await motion.click();
    await peer.locator("html[data-reduced-motion] > body").waitFor();
    const peerMotion = peer.getByRole("switch", { name: "Always animate" });
    assert.equal(await peerMotion.getAttribute("aria-checked"), "false");
  });
});
