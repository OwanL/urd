import assert from "node:assert/strict";
import test from "node:test";
import type { BrowserContext } from "playwright";
import type { UiPreferencePatch, UiPreferences } from "../../preferences/PreferencesClient.ts";
import { viteBrowserFixture } from "../support/ViteBrowserFixture.ts";

const fixture = viteBrowserFixture("AttentionSoundsFixture");

async function mockPreferences(context: BrowserContext) {
  let ui: UiPreferences = { alwaysAnimate: null, attentionSounds: null };
  const state = { nextFailure: null as Promise<void> | null };
  await context.route("**/api/preferences**", async (route) => {
    if (route.request().method() === "POST") {
      const failure = state.nextFailure;
      state.nextFailure = null;
      if (failure) {
        await failure;
        return route.fulfill({ status: 503 });
      }
      const patch = route.request().postDataJSON() as UiPreferencePatch;
      ui = { ...ui, ...patch };
    }
    await route.fulfill({ json: { ui } });
  });
  return state;
}

void test("browser chimes work in the background without keeping chat subscriptions", async (t) => {
  const context = await fixture.newContext(t);
  await mockPreferences(context);
  const page = await context.newPage();
  await page.goto(await fixture.url());
  await page.waitForFunction(() => window.attentionFixture?.registrations.length === 1);
  const send = (kind: string) =>
    page.evaluate((kind) => window.attentionFixture.send("attention", { kind }), kind);
  const flushEvents = async (marker: string) => {
    await page.evaluate((detail) => {
      window.attentionFixture.send("browser-provisioning", { state: "downloading", detail });
    }, marker);
    await page.waitForFunction(
      (text) => document.querySelector("output")?.textContent === text,
      marker,
    );
  };
  await send("question"); // No user gesture yet.
  await flushEvents("before gesture");
  assert.deepEqual(await page.evaluate(() => window.attentionFixture.frequencies), []);
  await page.getByRole("button", { name: "Use Urd" }).click();
  await page.evaluate(() => window.attentionFixture.setHidden(true));
  await page.waitForFunction(() => window.attentionFixture.registrations.length === 2);
  assert.deepEqual(await page.evaluate(() => window.attentionFixture.registrations[1]), {
    open: [],
    watched: [],
  });
  await send("question");
  await send("completion");
  await send("unknown");
  await flushEvents("after chimes");
  const notes = await page.evaluate(() => window.attentionFixture.frequencies);
  assert.equal(notes.length, 4);
  assert.ok(notes[0]! > notes[1]!, "the question chime descends");
  assert.ok(notes[2]! < notes[3]!, "the completion chime rises");

  await page.evaluate(() => window.attentionFixture.setHidden(false));
  await page.waitForFunction(() => window.attentionFixture.registrations.length === 3);
  assert.equal(await page.evaluate(() => window.attentionFixture.streamCount), 1);
  const sounds = page.getByRole("checkbox", { name: "Sounds" });
  await sounds.uncheck();
  await send("question");
  await flushEvents("muted");
  assert.deepEqual(await page.evaluate(() => window.attentionFixture.frequencies), notes);
  await page.locator("input:enabled").first().waitFor();
  await page.reload();
  await page.locator("input:enabled").first().waitFor();
  assert.equal(await sounds.isChecked(), false);
});

void test("motion rolls back a failed save and syncs successful saves across tabs", async (t) => {
  const context = await fixture.newContext(t, { reducedMotion: "reduce" });
  const mock = await mockPreferences(context);
  const page = await context.newPage();
  await page.goto(await fixture.url());
  const motion = page.getByRole("checkbox", { name: "Always animate" });
  assert.equal(await motion.isChecked(), false);
  await page.locator("html[data-reduced-motion] > body").waitFor();

  const peer = await context.newPage();
  await peer.goto(await fixture.url());
  await peer.locator("input:enabled").first().waitFor();
  let releaseFailure!: () => void;
  mock.nextFailure = new Promise<void>((resolve) => {
    releaseFailure = resolve;
  });
  try {
    await motion.check();
    await page.locator("html[data-reduced-motion] > body").waitFor({ state: "hidden" });
    assert.equal(await motion.isDisabled(), true);
  } finally {
    releaseFailure();
  }
  await page.getByRole("alert").waitFor();
  assert.equal(await motion.isChecked(), false);
  await page.locator("html[data-reduced-motion] > body").waitFor();

  await motion.check();
  await peer.locator("html[data-reduced-motion] > body").waitFor({ state: "hidden" });
  const peerMotion = peer.getByRole("checkbox", { name: "Always animate" });
  assert.equal(await peerMotion.isChecked(), true);
  await peer.reload();
  await peer.locator("input:enabled").first().waitFor();
  assert.equal(await peerMotion.isChecked(), true);
});
