import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("BashStreamingFixture");
const command = "printf abcdefghijklmnopqrstuvwxyz";
const draftSelector = '[data-streaming-draft="entry"]';

void test("streaming highlight styles are confined to text being revealed", async (t) => {
  const page = await fixture.newPage(t, { reducedMotion: "no-preference" });
  await page.clock.install({ time: new Date(0) });
  await page.goto(await fixture.url());
  await page.locator('[data-fixture-applied-draft="drafting"]').waitFor();
  await page.clock.pauseAt(new Date(60_000));
  const preview = page.locator('[data-streaming-field="preview"]');
  const hasFade = (node: Element) =>
    getComputedStyle(node, "::highlight(urd-streaming-0)").color !== getComputedStyle(node).color;
  assert.equal(await preview.evaluate(hasFade), false);
  await page.getByRole("button", { name: "Chunk 2" }).dispatchEvent("click");
  await page.clock.runFor(32);
  assert.equal(await preview.evaluate(hasFade), true);
  assert.equal(await page.locator("[data-transcript]").evaluate(hasFade), false);
  await page.clock.fastForward(500);
  assert.equal(await preview.evaluate(hasFade), false);
});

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

  for (const field of ["request", "execution"]) {
    await t.test(`${field} mismatch does not borrow a draft label`, async () => {
      await page.goto(await fixture.url());
      await page.getByRole("button", { name: `Mismatched ${field}` }).click();
      const promoted = page.locator(
        `[data-fixture-stage="wrong-${field}"][data-fixture-applied-draft="promoted"]`,
      );
      await promoted.waitFor();
      assert.equal(await promoted.getAttribute("data-fixture-applied-label"), "false");
      const row = promoted.locator('[data-transcript-row="entry"] [data-tool-row-kind="call"]');
      await row.waitFor();
      assert.equal(await row.getAttribute("data-tool-status"), "running");
      assert.equal(await row.locator("[data-tool-title]").count(), 0);
    });
  }

  await t.test("a command received fully drafted stays open until promotion", async () => {
    await page.goto(await fixture.url("?long&drafted"));
    const draft = page.locator(draftSelector);
    const preview = draft.locator(".tool-row-draft-preview");
    const expected = "second line";
    await draft.getByText("Drafted", { exact: true }).waitFor();
    assert.ok(await preview.isVisible());
    assert.match(await preview.innerText(), /\n.*second line/);
    assert.equal(await draft.locator("[data-tool-title]").innerText(), "Terminal");
    const dimensions = await preview.evaluate((node) => ({
      panel: node.getBoundingClientRect(),
      header: node.parentElement!.querySelector(".tool-call-header")!.getBoundingClientRect(),
    }));
    assert.ok(dimensions.panel.top >= dimensions.header.bottom - 1 && dimensions.panel.height > 24);
    await page.waitForFunction(
      () =>
        !document
          .querySelector('[data-streaming-draft="entry"]')
          ?.getAnimations()
          .some((a) => a.playState === "running"),
    );
    const before = (await draft.boundingBox())!.height;
    await page.evaluate(() => {
      const animate = Element.prototype.animate;
      Element.prototype.animate = function (keyframes, options) {
        const animation = animate.call(this, keyframes, options);
        if (this.matches('[data-streaming-draft="entry"]')) animation.playbackRate = 0.05;
        return animation;
      };
    });
    await page.getByRole("button", { name: "Promote before row" }).click();
    await page.locator('[data-fixture-applied-draft="promoted"]').waitFor();
    const outgoing = draft.locator("[data-live-height-outgoing]");
    await outgoing.waitFor();
    assert.equal(await outgoing.getAttribute("aria-hidden"), "true");
    assert.equal(await outgoing.getAttribute("inert"), "");
    assert.match((await outgoing.textContent()) ?? "", new RegExp(expected));
    const geometry = await draft.evaluate((row) => {
      const animation = row.getAnimations().find((a) => a.playState === "running")!;
      animation.currentTime = Number(animation.effect!.getTiming().duration) * 0.15;
      const box = row.getBoundingClientRect();
      const text = row
        .querySelector("[data-live-height-outgoing] .tool-row-draft-preview-content")!
        .getBoundingClientRect();
      return {
        height: box.height,
        natural: row.firstElementChild!.getBoundingClientRect().height,
        clipped: text.top < box.bottom && text.bottom > box.bottom,
        overflow: getComputedStyle(row).overflow,
      };
    });
    assert.ok(geometry.height < before && geometry.height > geometry.natural);
    assert.ok(geometry.clipped);
    assert.match(geometry.overflow, /clip|hidden/);
    await draft.evaluate((row) => row.getAnimations().forEach((a) => a.finish()));
    await outgoing.waitFor({ state: "detached" });
    assert.equal(await preview.count(), 0);
  });
});
