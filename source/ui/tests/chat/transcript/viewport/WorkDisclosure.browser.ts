import assert from "node:assert/strict";
import test from "node:test";
import { afterPaint } from "../../../support/AfterPaint.ts";
import { chromiumFixture } from "../../../support/ChromiumFixture.ts";
import { deferred } from "../../../support/Deferred.ts";
import { transcriptHostFixture, waitForRun } from "../TranscriptHost.ts";

const chromium = chromiumFixture();
const getHost = transcriptHostFixture();
const watch = "**/api/events/*/transcript";

void test("the expanded work disclosure scrolls away with the transcript", async (t) => {
  const host = await getHost();
  const session = await host.create();
  const steps = Array.from({ length: 36 }, (_, i) => `Checking result ${i}.`);
  host.model.enqueue({
    text: steps.join("\n\n"),
    chunkSize: 4096,
    toolCall: { id: "check", name: "read", arguments: { path: "missing-fixture" } },
  });
  host.model.enqueue({ text: "Final answer." });
  await waitForRun(host.client, session, await host.run(session, "Check the results"));
  const page = await host.browserPage(
    await chromium.newContext(t, { viewport: { width: 900, height: 650 } }),
    session,
  );
  const port = page.getByRole("region", { name: "Conversation" });
  const work = page.getByRole("button", { name: /Worked for/ });
  const expanded = page.getByRole("button", { name: /Worked for/, expanded: true });
  await port.evaluate((node) => (node.scrollTop = 0));
  await afterPaint(page);
  const closed = (await work.boundingBox())!;
  await page.route(watch, (route) => route.fulfill({ status: 503 }), { times: 1 });
  await work.click();
  await page.getByRole("alert").filter({ hasText: "Retry" }).waitFor();
  assert.notEqual(await work.getAttribute("aria-busy"), "true");
  assert.equal(await work.getAttribute("aria-expanded"), "false");
  const gate = deferred<void>();
  await page.route(watch, async (route) => {
    await gate.promise;
    await route.continue();
  });
  try {
    const opening = page.waitForRequest(watch);
    await work.click();
    await opening;
    await afterPaint(page);
    assert.equal(await work.getAttribute("aria-busy"), "true", "retry opens the visible fold");
    assert.ok(await work.evaluate((node) => node.hasAttribute("data-open")));
    assert.equal(await work.getAttribute("aria-expanded"), "false", "details not yet displayed");
    const closing = page.waitForRequest(watch);
    await page.keyboard.press("Space");
    await closing;
    await afterPaint(page);
    assert.notEqual(await work.getAttribute("aria-busy"), "true", "second toggle cancels opening");
    await page.keyboard.press("Enter");
    await afterPaint(page);
    assert.equal(await work.getAttribute("aria-busy"), "true");
  } finally {
    gate.resolve();
  }
  await expanded.waitFor();
  assert.notEqual(await work.getAttribute("aria-busy"), "true");
  await afterPaint(page);
  const initial = (await work.boundingBox())!;
  assert.ok(
    Math.abs(initial.y - closed.y) <= 1,
    `opening moved the heading from ${closed.y} to ${initial.y}`,
  );
  const top = (await port.boundingBox())!.y;
  await port.evaluate((node) => (node.scrollTop = 240));
  await afterPaint(page);
  const scrolled = (await work.boundingBox())!;
  assert.ok(scrolled.y + scrolled.height <= top, "the heading should be above the conversation");

  await port.evaluate((node) => (node.scrollTop = 0));
  await afterPaint(page);
  assert.equal((await work.boundingBox())!.y, initial.y);
  await work.press("Space");
  await page.getByRole("button", { name: /Worked for/, expanded: false }).waitFor();
  assert.ok(await work.evaluate((button) => button === document.activeElement));
  await page.keyboard.press("Enter");
  await expanded.waitFor();
});

void test("opening a subagent from expanded work and returning acknowledge the pending destination", async (t) => {
  const host = await getHost();
  const session = await host.create();
  host.model.enqueue({
    text: "",
    toolCall: {
      id: "check",
      name: "subagent",
      arguments: { bucket: "small", includeUserInput: false, task: "Return a short report." },
    },
  });
  host.model.enqueue({ text: "Fixture report." });
  host.model.enqueue({ text: "Child finished." });
  await waitForRun(host.client, session, await host.run(session, "Delegate a task."));
  const page = await host.browserPage(await chromium.newContext(t), session);
  const work = page.getByRole("button", { name: /Worked for/ });
  await work.click();
  const child = page.locator("#chat-view button.subagent-title");
  const parent = page.getByRole("navigation", { name: "Conversation path" }).getByRole("button");
  await child.waitFor();
  await page.route(watch, (route) => route.fulfill({ status: 503 }), { times: 1 });
  await child.click();
  await page.getByRole("alert").filter({ hasText: "Retry" }).waitFor();
  assert.notEqual(await child.getAttribute("aria-busy"), "true");
  assert.equal(await parent.isVisible(), false);
  for (const control of [child, parent]) {
    await control.waitFor();
    const gate = deferred<void>();
    await page.route(
      watch,
      async (route) => {
        await gate.promise;
        await route.continue();
      },
      { times: 1 },
    );
    try {
      const requested = page.waitForRequest(watch);
      await control.press("Enter");
      await requested;
      await afterPaint(page);
      assert.equal(await control.getAttribute("aria-busy"), "true");
      assert.ok(await control.evaluate((button) => button === document.activeElement));
      await page.keyboard.press("Space");
      await afterPaint(page);
      assert.equal(
        await control.getAttribute("aria-busy"),
        "true",
        "repeat keeps the pending handoff",
      );
    } finally {
      gate.resolve();
    }
  }
  await child.waitFor();
  assert.notEqual(await child.getAttribute("aria-busy"), "true");
  assert.equal(await work.getAttribute("aria-expanded"), "true");
});
