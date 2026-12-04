import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { installHeldTranscriptSnapshot } from "./HeldTranscriptSnapshot.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";
import { afterPaint, visibleTranscriptText } from "./TranscriptFrames.ts";

void test(
  "seeking an idle transcript preserves confirmed session indicators",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const id = await host.create();
    const text = Array.from(
      { length: 180 },
      (_, index) => `Paragraph ${index}: ${"Synthetic text. ".repeat(12)}`,
    ).join("\n\n");
    await waitForRun(
      host.client,
      id,
      await host.run(id, "Opening prompt", {
        text,
        usage: { inputTokens: 1400, outputTokens: 10 },
      }),
    );
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const metadataReads: string[] = [];
    const promptCache = "/api/usage/prompt-cache";
    const userQuestions = `/api/sessions/${id}/user-questions`;
    const page = await host.browserPage(
      await browser.newContext({ viewport: { width: 1280, height: 800 }, reducedMotion: "reduce" }),
      id,
      async (page) => {
        page.on("request", (request) => {
          const { pathname } = new URL(request.url());
          if (
            request.method() === "GET" &&
            (pathname === promptCache || pathname === userQuestions)
          )
            metadataReads.push(pathname);
        });
        await installHeldTranscriptSnapshot(page);
      },
    );
    await visibleTranscriptText(page, "Paragraph 179:");
    const context = page.getByRole("button", { name: /^Context window:/ });
    await page.waitForFunction(() =>
      [...document.querySelectorAll('button[aria-label^="Context window:"]')].some(
        (button) => !button.getAttribute("aria-label")?.includes("?/?"),
      ),
    );
    const composer = page.getByRole("textbox", { name: "Message" });
    const send = page.getByRole("button", { name: "Send", exact: true });
    await composer.fill("Draft while reading");
    assert.equal(await send.isEnabled(), true);
    assert.equal(await context.isEnabled(), true);
    await afterPaint(page);
    const readsBefore = metadataReads.length;
    assert.ok(metadataReads.includes(promptCache));
    assert.ok(metadataReads.includes(userQuestions));
    const before = await context.getAttribute("aria-label");
    const time = page.getByRole("button", { name: /^Agent working time:/ });
    const cost = page.getByRole("button", { name: /^Session API-equivalent cost:/ });
    const workingTime = await time.getAttribute("aria-label");
    const sessionCost = await cost.getAttribute("aria-label");
    await page.evaluate(() => window.transcriptSnapshotGate.arm("fraction"));
    await page.getByRole("region", { name: "Conversation" }).press("Home");
    await page.waitForFunction(
      () =>
        window.transcriptSnapshotGate.parts > 0 &&
        window.transcriptSnapshotGate.parts === window.transcriptSnapshotGate.received,
    );
    assert.equal(await context.getAttribute("aria-label"), before);
    assert.equal(await time.getAttribute("aria-label"), workingTime);
    assert.equal(await cost.getAttribute("aria-label"), sessionCost);
    assert.equal(
      await context.isDisabled(),
      true,
      "retained indicators do not grant Compact authority",
    );
    assert.equal(
      await send.isDisabled(),
      true,
      "same-session Send still waits for an applied watch",
    );
    await page.evaluate(() => window.transcriptSnapshotGate.release());
    await visibleTranscriptText(page, "Opening prompt");
    await afterPaint(page);
    assert.equal(await composer.inputValue(), "Draft while reading");
    assert.equal(await context.isEnabled(), true);
    assert.equal(await send.isEnabled(), true);
    assert.equal(metadataReads.length, readsBefore, metadataReads.slice(readsBefore).join(", "));

    await waitForRun(
      host.client,
      id,
      await host.run(id, "A later prompt", {
        text: "A later reply",
        usage: { inputTokens: 2800, outputTokens: 20 },
      }),
    );
    await page.getByRole("button", { name: /^Context window: 2\.8k\// }).waitFor();
  },
);

void test(
  "seeking during a run keeps Stop and Activity on the confirmed execution",
  { timeout: 120_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const id = await host.create();
    const history = Array.from(
      { length: 180 },
      (_, index) => `Paragraph ${index}: ${"Synthetic text. ".repeat(12)}`,
    ).join("\n\n");
    await waitForRun(host.client, id, await host.run(id, "Opening prompt", { text: history }));
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const page = await host.browserPage(
      await browser.newContext({ viewport: { width: 1280, height: 800 }, hasTouch: true }),
      id,
      installHeldTranscriptSnapshot,
    );
    await visibleTranscriptText(page, "Paragraph 179:");
    const executionId = await host.run(id, "Running prompt", {
      text: "A long scripted response. ".repeat(100),
      chunkSize: 25,
      delayMs: 1_000,
    });
    const stop = page.getByRole("button", { name: "Stop", exact: true });
    await stop.waitFor();
    await visibleTranscriptText(page, "A long scripted response.");
    await page.evaluate(() => window.transcriptSnapshotGate.arm("fraction"));
    await page.getByRole("region", { name: "Conversation" }).press("Home");
    await page.waitForFunction(
      () =>
        window.transcriptSnapshotGate.parts > 0 &&
        window.transcriptSnapshotGate.parts === window.transcriptSnapshotGate.received,
    );
    await afterPaint(page);
    assert.equal(
      await stop.isVisible(),
      true,
      `Stop remains visible during replacement: ${(await page.evaluate(() => window.transcriptSnapshotGate.trace)).join(", ")}`,
    );
    assert.equal(await stop.getAttribute("aria-disabled"), "false");
    const activity = page.getByRole("button", { name: "Activity", exact: true });
    assert.equal(await activity.isVisible(), true, "Activity remains available during replacement");
    await activity.click();
    await page.getByRole("dialog", { name: "Activity" }).waitFor();
    const request = page.waitForRequest(
      (request) => request.method() === "POST" && request.url().includes("/stop"),
    );
    await stop.click();
    const sent = await request;
    assert.ok(sent.url().includes(executionId), sent.url());
    assert.deepEqual(sent.postDataJSON(), { expectedAction: "interrupt" });
    await page.evaluate(() => window.transcriptSnapshotGate.release());
  },
);
