import assert from "node:assert/strict";
import test from "node:test";
import {
  firstSendFixture,
  holdAcceptanceReceipt,
  holdTranscriptWatch,
} from "./FirstSendFixture.ts";
import { waitForRun } from "./TranscriptHost.ts";

void test(
  "settled first Send does not reveal a fake Stop during transcript handoff",
  { timeout: 60_000 },
  async (t) => {
    const prompt = "Settled first send handoff unique prompt";
    const answer = "Settled first send response " + "streaming ".repeat(8);
    const { host, page } = await firstSendFixture(t, prompt, {
      text: answer,
      delayMs: 40,
      chunkSize: 5,
    });
    const acceptance = await holdAcceptanceReceipt(t, page);
    await page.getByRole("button", { name: "Send", exact: true }).click();
    const { sessionId: session, executionId: execution } = await acceptance.receipt;
    const watch = await holdTranscriptWatch(t, page, session);
    acceptance.release();
    await watch.requested;
    await waitForRun(host.client, session, execution);
    assert.equal(
      await page
        .getByRole("region", { name: "New chat", exact: true })
        .locator(".composer-action")
        .getAttribute("data-state"),
      "starting",
      "the source composer stays busy until the destination has a transcript",
    );
    assert.ok(
      host.model.calls.some(
        ({ request }) =>
          request.tools?.some((tool) => tool.function?.name === "write") === true &&
          JSON.stringify(request.messages).includes(prompt),
      ),
      "the intended first-turn request consumed the scripted reply",
    );
    await page.evaluate((sessionId) => {
      const state = {
        frames: [] as { selected: boolean; state: string | null; label: string | null }[],
        handle: 0,
      };
      (window as unknown as { settledActionFrames: typeof state }).settledActionFrames = state;
      const sample = () => {
        const button = Array.from(document.querySelectorAll<HTMLElement>(".composer-action")).find(
          (element) => element.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }),
        );
        state.frames.push({
          selected:
            document.getElementById(`tab-${sessionId}`)?.getAttribute("aria-selected") === "true",
          state: button?.dataset.state ?? null,
          label: button?.getAttribute("aria-label") ?? null,
        });
        state.handle = requestAnimationFrame(sample);
      };
      sample();
    }, session);
    watch.release();
    await page.getByText("Settled first send response", { exact: false }).waitFor();
    await page.waitForFunction(() =>
      Array.from(document.querySelectorAll<HTMLElement>(".composer-action")).some(
        (button) =>
          button.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }) &&
          button.dataset.state === "idle",
      ),
    );
    // Observe beyond the reveal so a delayed fake Stop is captured too.
    await page.waitForTimeout(300);
    const frames = await page.evaluate(() => {
      const state = (
        window as unknown as {
          settledActionFrames: {
            frames: { selected: boolean; state: string | null; label: string | null }[];
            handle: number;
          };
        }
      ).settledActionFrames;
      cancelAnimationFrame(state.handle);
      return state.frames;
    });
    assert.ok(
      frames.filter((frame) => frame.selected).length > 2,
      "sampled the revealed destination",
    );
    assert.deepEqual(
      frames.filter(
        (frame) => frame.selected && (frame.state === "running" || frame.label === "Stop"),
      ),
      [],
      "a completed run must never expose a fake Stop after reveal",
    );
  },
);
