import assert from "node:assert/strict";
import test from "node:test";
import { chromiumFixture } from "../../support/ChromiumFixture.ts";
import { visibleTranscriptText } from "./TranscriptFrames.ts";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

const chromium = chromiumFixture();

void test(
  "provider errors stay with the failed turn after a later reply and reload, not in model context",
  { timeout: 30_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const sessionId = await host.create();
    const page = await host.browserPage(await chromium.newContext(t), sessionId);
    const transcript = page.locator(".transcript-surface:not([aria-hidden=true])");
    const failedPrompt = "Keep this attempted prompt.";
    const laterPrompt = "Give a separate short answer.";
    const answer = "The later response succeeded.";
    const error = "Fixture rejected this request.";

    await host.run(sessionId, failedPrompt, { text: "", httpError: error });
    await visibleTranscriptText(page, error);
    const afterFailure = await transcript.innerText();

    const laterRun = await host.run(sessionId, laterPrompt, { text: answer });
    await waitForRun(host.client, sessionId, laterRun);
    await visibleTranscriptText(page, answer);
    const afterReply = await transcript.innerText();
    const messages = JSON.stringify(host.model.calls.at(-1)?.request.messages ?? []);
    assert.ok(messages.includes(failedPrompt));
    assert.ok(messages.includes(laterPrompt));
    assert.ok(!messages.includes(error));

    await page.reload();
    await visibleTranscriptText(page, answer);
    const afterReload = await transcript.innerText();
    for (const text of [afterFailure, afterReply, afterReload]) {
      assert.equal(text.split(error).length - 1, 1, text);
      assert.ok(text.includes(failedPrompt) && text.indexOf(error) > text.indexOf(failedPrompt));
    }
    for (const text of [afterReply, afterReload])
      assert.ok(text.indexOf(error) < text.indexOf(laterPrompt));
  },
);
