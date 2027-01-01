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

async function openTranscript(reducedMotion: "reduce" | "no-preference") {
  const page = await activityPage();
  await page.emulateMedia({ reducedMotion });
  await page.waitForFunction(
    (reduce) => document.documentElement.hasAttribute("data-reduced-motion") === reduce,
    reducedMotion === "reduce",
    { polling: 10 },
  );
  await page.evaluate(() => window.resetRunActivity());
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

void test("the wait sweep fades with its caption instead of floating over the reply", async () => {
  const { page, line, stage } = await openTranscript("no-preference");
  await stage("standalone");
  await page.clock.runFor(900);
  await stage("text");
  assert.equal(await line.getAttribute("aria-hidden"), "true");
  const handoff = await line.evaluate((node) => {
    const row = document.querySelector(".transcript-block:has(.message-assistant)")!;
    for (const animation of [...node.getAnimations({ subtree: true }), ...row.getAnimations()])
      if (animation instanceof CSSTransition || animation instanceof CSSAnimation)
        animation.currentTime = 100;
    return {
      caption: getComputedStyle(node.querySelector(".run-activity-caption")!).opacity,
      sweep: getComputedStyle(node.querySelector("svg > g")!).opacity,
      reply: Number(getComputedStyle(row).opacity),
      translate: getComputedStyle(row).translate,
    };
  });
  assert.equal(handoff.caption, "0");
  assert.equal(handoff.sweep, "0");
  assert.ok(handoff.reply > 0, "the disappearing label should not leave a blank beat");
  assert.equal(handoff.translate, "none", "the reply should not slide up again as it fades in");
});

void test("queueing during a wait keeps the line attached to the work", async () => {
  const { page, line, stage } = await openTranscript("reduce");
  await page.clock.runFor(320);
  await stage("queue");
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
