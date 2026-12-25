import assert from "node:assert/strict";
import { describe, test } from "node:test";
import { viteBrowserFixture } from "../../support/ViteBrowserFixture.ts";
import { mockPreferences } from "../../support/ChromeControlsSupport.ts";

const attention = viteBrowserFixture("AttentionSoundsFixture");

void describe("Attention sounds", { concurrency: 3 }, () => {
  void test("browser chimes work in the background without keeping chat subscriptions", async (t) => {
    const context = await attention.newContext(t);
    await mockPreferences(context);
    const page = await context.newPage();
    await page.goto(await attention.url());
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
    const sounds = page.getByRole("switch", { name: "Question and completion sounds" });
    await sounds.click();
    await send("question");
    await flushEvents("muted");
    assert.deepEqual(await page.evaluate(() => window.attentionFixture.frequencies), notes);
    await page
      .getByRole("switch", { name: "Question and completion sounds", disabled: false })
      .waitFor();
    assert.equal(await sounds.getAttribute("aria-checked"), "false");
  });

  void test("closing a chat discards browser refresh hints, including late arrivals", async (t) => {
    const context = await attention.newContext(t);
    await mockPreferences(context);
    const page = await context.newPage();
    await page.goto(await attention.url());
    await page.waitForFunction(() => window.attentionFixture?.registrations.length === 1);
    await page.evaluate(() => window.attentionFixture.send("browser", { session: "chat" }));
    await page.locator('output[data-refresh="chat"]').waitFor({ state: "attached" });
    await page.getByRole("button", { name: "Close chat" }).click();
    await page.waitForFunction(() => window.attentionFixture.registrations.length === 2);
    await page.locator('output[data-refresh=""]').waitFor({ state: "attached" });
    await page.evaluate(() => {
      window.attentionFixture.send("browser", { session: "chat" });
      window.attentionFixture.send("browser-provisioning", {
        state: "downloading",
        detail: "Done",
      });
    });
    await page.getByText("Done", { exact: true }).waitFor();
    assert.equal(await page.locator("output").getAttribute("data-refresh"), "");
  });
});
