import assert from "node:assert/strict";
import test, { before } from "node:test";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("RunActivityFixture");

const activityPage = fixture.serialPage();

before(async () => {
  const page = await activityPage();
  page.setDefaultTimeout(5_000);
  await page.clock.install({ time: new Date(0) });
  await page.clock.pauseAt(new Date(60_000));
  await page.goto(await fixture.url());
});

async function openTranscript(reducedMotion: "reduce" | "no-preference", queued = false) {
  const page = await activityPage();
  await page.emulateMedia({ reducedMotion });
  await page.waitForFunction(
    (reduce) => document.documentElement.hasAttribute("data-reduced-motion") === reduce,
    reducedMotion === "reduce",
    { polling: 10 },
  );
  await page.evaluate((queued) => window.resetActivity(queued), queued);
  const line = page.locator(".run-activity");
  const stage = (name: string) =>
    page.getByRole("button", { name, exact: true }).dispatchEvent("click");
  const height = () => line.evaluate((node) => node.getBoundingClientRect().height);
  return { page, line, stage, height };
}

void test("a quiet wait extends the batch only after 320ms and yields to visible work", async () => {
  const { page, line, stage, height } = await openTranscript("reduce");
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

void test("a draft interrupts the opening bend without a jump or a stale label", async () => {
  const { page, line, stage, height } = await openTranscript("no-preference");
  await page.clock.runFor(520);
  const peak = await height();
  assert.ok(peak > 0 && peak < 30);
  await stage("draft");
  assert.equal(await line.getAttribute("aria-hidden"), "true");
  assert.equal(await height(), peak);
  const draft = page.locator("[data-streaming-draft]");
  const visible = await draft.evaluate((node) => {
    for (const animation of node.getAnimations()) animation.currentTime = 0;
    return Number(getComputedStyle(node).opacity);
  });
  assert.ok(visible > 0, "opening a draft must not reserve invisible space during the wait");
  assert.equal(await line.locator(".run-activity-caption").isVisible(), false);
  await stage("promoted");
  const tool = page.locator('[data-transcript-row="call-2"]');
  assert.equal(
    await tool.evaluate((node) => getComputedStyle(node).opacity),
    "1",
    "promotion must not restart the wait entrance",
  );
  await page.clock.runFor(180);
  const closing = await height();
  assert.ok(closing > 0 && closing < peak);
  await page.clock.runFor(260);
  assert.equal(await line.count(), 0);
  assert.equal(await page.locator("[data-wait-rail], [data-wait-leaving]").count(), 0);
});

void test("a queued message stays visible as it replaces the queue during a wait", async () => {
  const { page, stage } = await openTranscript("no-preference", true);
  await page.clock.runFor(900);
  await page.evaluate(() => {
    const animate = Element.prototype.animate;
    Element.prototype.animate = function (frames, options) {
      const animation = animate.call(this, frames, options);
      animation.pause();
      return animation;
    };
  });
  await stage("placed");
  const row = page.locator('[data-transcript-row="queued"]');
  const first = await row.evaluate((node) => {
    for (const animation of node.getAnimations()) animation.currentTime = 0;
    return { opacity: getComputedStyle(node).opacity, height: node.getBoundingClientRect().height };
  });
  assert.equal(first.opacity, "1");
  assert.ok(first.height >= 30, `the first line must inherit queue space, got ${first.height}px`);
  assert.equal(await page.getByRole("region", { name: "Queued inputs" }).count(), 0);
});

for (const initial of [false, true]) {
  void test(`queueing ${initial ? "before" : "during"} a wait keeps the line attached to the work`, async () => {
    const { page, line, stage } = await openTranscript("reduce", initial);
    await page.clock.runFor(320);
    if (!initial) await stage("queue");
    const queue = page.getByRole("region", { name: "Queued inputs" });
    const aboveQueue = async () => {
      const wait = await line.boundingBox();
      const queued = await queue.boundingBox();
      assert.ok(wait && queued && wait.y + wait.height <= queued.y);
      return wait.y;
    };
    const batch = await page.locator("[data-wait-rail]").boundingBox();
    assert.ok(batch && Math.abs(batch.y + batch.height - (await aboveQueue())) < 1);
    await stage("queue");
    assert.equal(await queue.count(), 0);
    assert.equal(await page.locator(".run-activity.is-batched").count(), 1);
    await stage("queue");
    await stage("standalone");
    await page.clock.runFor(600);
    assert.equal(await page.locator(".run-activity.is-batched").count(), 0);
    await aboveQueue();
  });
}

void test("a running background command shows both the parked wait and the next model wait", async () => {
  const { page, line, stage } = await openTranscript("reduce");
  await stage("backgroundWait");
  await page.clock.runFor(600);
  assert.equal(await page.locator('[data-tool-background="true"]').count(), 1);
  const label = line.locator(".run-activity-label");
  assert.equal(await label.textContent(), "Waiting for command");
  await stage("backgroundModel");
  await page.clock.runFor(320);
  assert.equal(await label.textContent(), "Waiting for model");
});

void test("a fresh measured wait with the same label gets its own timer", async () => {
  const { page, line, stage } = await openTranscript("reduce");
  await page.clock.runFor(320);
  assert.equal(await line.getByRole("timer").count(), 1);
  await stage("restarted");
  await page.clock.runFor(320);
  assert.equal(await line.count(), 1);
  assert.equal(await line.getByRole("timer").count(), 0);
});

void test("leading whitespace keeps the current wait and timer until the first rendered block", async () => {
  const { page, line, stage } = await openTranscript("reduce");
  await stage("standalone");
  await page.clock.runFor(600);
  const timer = line.getByRole("timer");
  assert.equal(await timer.count(), 1);
  await stage("blank");
  await page.clock.runFor(50);
  assert.equal(await page.locator('[data-transcript-block="empty"]').count(), 1);
  assert.equal(await timer.count(), 1, "no interruption on the empty text row");
  await page.clock.runFor(600);
  assert.equal(await timer.count(), 1, "generation must not restart the wait clock");
  await stage("text");
  await page.clock.runFor(600);
  assert.equal(await line.count(), 0);
});
