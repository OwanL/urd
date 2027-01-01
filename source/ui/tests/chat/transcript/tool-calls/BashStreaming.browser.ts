import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("BashStreamingFixture");
const command = "printf abcdefghijklmnopqrstuvwxyz";
const draftSelector = '[data-streaming-draft="entry"]';

void test("Bash drafts use the shared preview and handoff", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "no-preference" });
  await t.test("stream, promote and close", async () => {
    await page.goto(await fixture.url());
    const draft = page.locator(draftSelector);
    const preview = draft.locator('.tool-row-draft-preview [data-streaming-field="preview"]');
    await preview.waitFor();
    assert.equal(await preview.innerText(), "printf abcdefgh");
    assert.equal(await draft.locator("[data-tool-title]").innerText(), "Terminal");
    await page.getByRole("button", { name: "Chunk 2" }).click();
    await page.waitForFunction(
      (text) =>
        document.querySelector('[data-streaming-draft="entry"] [data-streaming-field="preview"]')
          ?.textContent === text,
      command,
    );
    await page.getByRole("button", { name: "Finish arguments" }).click();
    await page
      .locator('[data-fixture-stage="drafted"][data-fixture-applied-draft="drafted"]')
      .waitFor();
    assert.equal(await draft.locator(".tool-row-status").innerText(), "Drafted");
    assert.ok(await preview.isVisible());
    assert.equal(await preview.innerText(), command);
    await page.evaluate(() => {
      const animate = Element.prototype.animate;
      Element.prototype.animate = function (keyframes, options) {
        const animation = animate.call(this, keyframes, options);
        if (this.matches("[data-tool-handoff-outgoing], [data-tool-handoff-incoming]"))
          animation.playbackRate = 0.05;
        return animation;
      };
    });
    await page.getByRole("button", { name: "Promote without label" }).click();
    const row = page.locator('[data-transcript-row="entry"] [data-tool-row-kind="call"]');
    await row.waitFor();
    const outgoing = page.locator("[data-tool-handoff-outgoing]");
    const incoming = page.locator("[data-tool-handoff-incoming]");
    await outgoing.waitFor();
    await incoming.waitFor();
    assert.equal(await outgoing.getAttribute("aria-hidden"), "true");
    assert.equal(
      await outgoing.locator("[data-tool-title]").isVisible(),
      false,
      "the old header must not paint over the command as its preview closes",
    );
    assert.equal(await incoming.evaluate((node) => getComputedStyle(node).opacity), "1");
    await page
      .locator("[data-tool-handoff-outgoing], [data-tool-handoff-incoming]")
      .evaluateAll((nodes) =>
        nodes.forEach((node) => node.getAnimations().forEach((a) => a.finish())),
      );
    await outgoing.waitFor({ state: "detached" });
    assert.equal(await incoming.count(), 0);
    assert.equal(await row.getAttribute("data-tool-status"), "running");
    const running = row.getByRole("img", { name: "Running" });
    await running.waitFor();
    assert.equal(
      await page.getByRole("img", { name: "Running" }).count(),
      1,
      "only this execution",
    );
    assert.equal(await row.locator("[data-tool-title]").innerText(), command);
    assert.equal(
      await row.locator(".tool-row-arguments").innerText(),
      " abcdefghijklmnopqrstuvwxyz",
    );
    assert.equal(await row.locator(".tool-row-draft-preview").count(), 0);
    assert.equal(await page.locator('[data-transcript-row="other"] [data-tool-title]').count(), 0);
    assert.ok((await row.boundingBox())!.height <= 32);
    await page.getByRole("button", { name: "Supply final label" }).click();
    await page.waitForFunction(
      () =>
        document.querySelector('[data-transcript-row="entry"] [data-tool-title]')?.textContent ===
        "printf abcdefg…",
    );
    await page.getByRole("button", { name: "Close with label" }).click();
    await page
      .locator('[data-fixture-stage="closed-labeled"][data-fixture-applied-draft="none"]')
      .waitFor();
    assert.equal(await row.getAttribute("data-tool-status"), "completed");
    const flash = await row.evaluate((node) => {
      const animation = node
        .getAnimations({ subtree: true })
        .find((a) => a instanceof CSSAnimation && a.animationName === "tool-row-flash");
      const effect = animation?.effect;
      return (
        effect instanceof KeyframeEffect &&
        effect.target === node &&
        effect.getKeyframes().some((frame) => frame.backgroundColor)
      );
    });
    assert.ok(flash, "completion should highlight the background without covering the command");
    assert.equal(await running.count(), 0);
    assert.equal(await row.locator("[data-tool-title]").innerText(), "printf abcdefg…");
  });
});
