import assert from "node:assert/strict";
import test, { type TestContext } from "node:test";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("RunActivityFixture");

async function openTranscript(t: TestContext, reducedMotion: "reduce" | "no-preference") {
  const page = await fixture.newPage(t, { reducedMotion });
  page.setDefaultTimeout(5_000);
  await page.clock.install({ time: new Date(0) });
  await page.clock.pauseAt(new Date(60_000));
  await page.goto(await fixture.url());
  const line = page.locator(".run-activity");
  const stage = (name: string) =>
    page.getByRole("button", { name, exact: true }).dispatchEvent("click");
  const height = () => line.evaluate((node) => node.getBoundingClientRect().height);
  return { page, line, stage, height };
}

void test("a quiet wait extends the batch only after 320ms and yields to visible work", async (t) => {
  const { page, line, stage, height } = await openTranscript(t, "reduce");
  await page.clock.runFor(319);
  assert.equal(await line.count(), 0);
  await page.clock.runFor(1);
  assert.equal(await height(), 30, "no opening animation with reduced motion");
  assert.equal(await page.locator(".run-activity.is-batched .run-activity-time").count(), 1);
  assert.equal(await line.evaluate((node) => node.getAnimations({ subtree: true }).length), 0);

  for (const work of ["draft", "running", "pending", "text"]) {
    await stage(work);
    assert.equal(await line.count(), 0, "no closing animation with reduced motion");
    await page.clock.runFor(600);
    assert.equal(await line.count(), 0, `no duplicate indicator during ${work}`);
  }
  await stage("solo");
  await page.clock.runFor(600);
  assert.equal(await height(), 30);
  assert.equal(await page.locator(".run-activity.is-batched, .tool-rail").count(), 0);
  await stage("mixed");
  await page.clock.runFor(600);
  assert.equal(await page.locator("[data-rail-bridge]").count(), 1);
  assert.equal(await page.locator(".run-activity.is-batched").count(), 1);
});

void test("a draft interrupts the opening bend without a jump or a stale label", async (t) => {
  const { page, line, stage, height } = await openTranscript(t, "no-preference");
  await page.clock.runFor(520);
  const peak = await height();
  assert.ok(peak > 0 && peak < 30);
  await stage("draft");
  assert.equal(await line.getAttribute("aria-hidden"), "true");
  assert.equal(await height(), peak);
  await page.clock.runFor(180);
  const closing = await height();
  assert.ok(closing > 0 && closing < peak);
  await page.clock.runFor(260);
  assert.equal(await line.count(), 0);
  assert.equal(await page.locator("[data-wait-rail], [data-wait-leaving]").count(), 0);
});
