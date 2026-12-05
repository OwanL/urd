import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";
import { visibleTranscriptText } from "./TranscriptFrames.ts";

// Requires the Release server and production UI bundle.
void test(
  "work disclosure survives transcript eviction in both states",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const session = await host.create();
    for (let index = 0; index < 6; index++)
      host.model.enqueue({
        text: "",
        toolCall: {
          id: `fold-read-${index}`,
          name: "read",
          arguments: { path: "missing-fixture" },
        },
      });
    const subagentCallId = "fold-subagent";
    host.model.enqueue({
      text: "",
      toolCall: {
        id: subagentCallId,
        name: "subagent",
        arguments: {
          bucket: "small",
          includeUserInput: false,
          task: "Produce the fixture report.",
        },
      },
    });
    for (let index = 6; index < 12; index++)
      host.model.enqueue({
        text: "",
        toolCall: {
          id: `fold-read-${index}`,
          name: "read",
          arguments: { path: "missing-fixture" },
        },
      });
    host.model.enqueue({ text: "Fold persistence answer" });
    host.child.enqueue(
      { text: "The fold-boundary child report is ready." },
      (request) => request.tools?.some((tool) => tool.function?.name === "write") === true,
    );
    await waitForRun(host.client, session, await host.run(session, "Build a work history"));
    const neighbors: string[] = [];
    for (let index = 0; index < 4; index++) {
      const id = await host.create();
      await waitForRun(
        host.client,
        id,
        await host.run(id, `Neighbor ${index}`, { text: `Neighbor answer ${index}` }),
      );
      neighbors.push(id);
    }
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({
        viewport: { width: 900, height: 2_000 },
        reducedMotion: "reduce",
      }),
      session,
    );
    await visibleTranscriptText(page, "Fold persistence answer");
    const trigger = page.locator("[data-work-trigger]");
    await trigger.waitFor();
    assert.equal(await trigger.getAttribute("aria-expanded"), "false");
    assert.equal(await trigger.count(), 1, "one work disclosure controls the turn");
    assert.equal(await page.locator('[data-transcript-kind="tool"]').count(), 0);
    assert.equal(await page.locator("[data-subagent-row]").count(), 0);

    async function evictAndReturn() {
      for (const [index, id] of neighbors.entries()) {
        await page.locator(`#tab-${id}`).click();
        await visibleTranscriptText(page, `Neighbor answer ${index}`);
      }
      assert.equal(await trigger.count(), 0, "original transcript DOM must be evicted");
      await page.locator(`#tab-${session}`).click();
      await trigger.waitFor();
    }

    await trigger.click();
    await page.waitForFunction(() =>
      document.querySelector('[data-work-trigger][aria-expanded="true"]'),
    );
    await page.waitForFunction(
      () => document.querySelectorAll('[data-transcript-kind="tool"]').length === 13,
    );
    await page.locator(`[data-subagent-row][data-tool-call-id="${subagentCallId}"]`).waitFor();
    await visibleTranscriptText(page, "Fold persistence answer");
    await evictAndReturn();
    assert.equal(await trigger.getAttribute("aria-expanded"), "true");
    assert.equal(await page.locator('[data-transcript-kind="tool"]').count(), 13);
    await page.locator(`[data-subagent-row][data-tool-call-id="${subagentCallId}"]`).waitFor();
    await visibleTranscriptText(page, "Fold persistence answer");
    await trigger.click();
    await page.waitForFunction(() =>
      document.querySelector('[data-work-trigger][aria-expanded="false"]'),
    );
    await evictAndReturn();
    assert.equal(await trigger.getAttribute("aria-expanded"), "false");
    assert.equal(await page.locator('[data-transcript-kind="tool"]').count(), 0);
    assert.equal(await page.locator("[data-subagent-row]").count(), 0);
    await visibleTranscriptText(page, "Fold persistence answer");
  },
);
