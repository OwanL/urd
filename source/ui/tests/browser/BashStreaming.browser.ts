import assert from "node:assert/strict";
import test from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("BashStreamingFixture");
const command = "printf abcdefghijklmnopqrstuvwxyz";
const draftSelector = '[data-streaming-draft="entry"]';

void test("Bash drafts use the shared preview and handoff", async (t) => {
  await t.test("stream, promote and close", async (t) => {
    const page = await fixture.newPage(t, { reducedMotion: "no-preference" });
    await page.goto(await fixture.url());
    const draft = page.locator(draftSelector);
    const preview = draft.locator(".tool-row-draft-preview-content");
    await preview.waitFor();
    assert.equal(await preview.innerText(), "printf abcdefgh");
    assert.equal(await draft.locator("[data-tool-title]").innerText(), "Terminal");
    await page.getByRole("button", { name: "Chunk 2" }).click();
    await page.waitForFunction(
      (text) =>
        document.querySelector('[data-streaming-draft="entry"] .tool-row-draft-preview-content')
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
    await page.getByRole("button", { name: "Promote without label" }).click();
    const row = page.locator('[data-transcript-row="entry"] [data-tool-row-kind="call"]');
    await row.waitFor();
    assert.equal(await draft.count(), 0);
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
    assert.equal(await running.count(), 0);
    assert.equal(await row.locator("[data-tool-title]").innerText(), "printf abcdefg…");
  });

  for (const field of ["request", "execution"]) {
    await t.test(`${field} mismatch does not borrow a draft label`, async (t) => {
      const page = await fixture.newPage(t);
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

  await t.test("a command received fully drafted stays open until promotion", async (t) => {
    const page = await fixture.newPage(t, { reducedMotion: "no-preference" });
    await page.goto(await fixture.url("?long&drafted"));
    const draft = page.locator(draftSelector);
    const preview = draft.locator(".tool-row-draft-preview");
    await draft.getByText("Drafted", { exact: true }).waitFor();
    assert.ok(await preview.isVisible());
    assert.match(await preview.innerText(), /\n.*second line/);
    assert.equal(await draft.locator("[data-tool-title]").innerText(), "Terminal");
    const dimensions = await preview.evaluate((node) => ({
      panel: node.getBoundingClientRect(),
      header: node.parentElement!.querySelector(".tool-row")!.getBoundingClientRect(),
    }));
    assert.ok(dimensions.panel.top >= dimensions.header.bottom - 1 && dimensions.panel.height > 24);
    const before = (await draft.boundingBox())!.height;
    await page.getByRole("button", { name: "Promote before row" }).click();
    await page.locator('[data-fixture-applied-draft="promoted"]').waitFor();
    assert.ok((await draft.boundingBox())!.height < before);
    assert.doesNotMatch(await draft.innerText(), /second line/);
    assert.equal(await preview.count(), 0);
  });
});
